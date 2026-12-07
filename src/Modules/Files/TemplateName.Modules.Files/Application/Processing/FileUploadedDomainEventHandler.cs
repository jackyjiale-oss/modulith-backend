using Microsoft.Extensions.Logging;
using TemplateName.Application.Common.Messaging;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Application.Files.Upload;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Domain.Files.Events;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Application.Processing;

/// <summary>
/// Run by the Files outbox after an upload is saved (spec "Upload flow", step 5): scans the blob, and for an image re-encodes it and
/// writes a thumbnail, then stores the final size and checksum and sets <see cref="FileStatus.Available"/> or
/// <see cref="FileStatus.Quarantined"/>. A video may get a thumbnail from its poster frame (<see cref="IVideoPosterGenerator"/>); failing
/// that it is still made available. Delivery is at least once, so a file that is gone (deleted) or no longer
/// <see cref="FileStatus.Scanning"/> is left alone. An infected file, an image over the pixel cap and an undecodable image are
/// quarantined, and their blob stays for the retention sweep; so is a file whose blob is missing. Any other failure throws, and the
/// outbox retries.
/// </summary>
internal sealed partial class FileUploadedDomainEventHandler(
    IFileObjectRepository repository,
    IUnitOfWork unitOfWork,
    IFileStorage storage,
    IFileScanner scanner,
    IImageProcessor imageProcessor,
    IVideoPosterGenerator videoPosterGenerator,
    TimeProvider timeProvider,
    ILogger<FileUploadedDomainEventHandler> logger) : IDomainEventHandler<FileUploadedDomainEvent>
{
    public async Task HandleAsync(FileUploadedDomainEvent domainEvent, CancellationToken cancellationToken)
    {
        var file = await repository.GetByIdAsync(domainEvent.FileId, cancellationToken);
        if (file is null || file.Status != FileStatus.Scanning)
        {
            return;
        }

        Stream stored;
        try
        {
            stored = await storage.OpenReadAsync(file.StorageKey, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            // The ambiguous commit: the upload's save threw after the database had committed, so the upload deleted the blob and the
            // row stayed. A retry would never find it; quarantine the file so it stops counting as Scanning and retention reclaims it.
            LogBlobMissing(logger, file.Id);
            await QuarantineAsync(file, cancellationToken);
            return;
        }

        ScanVerdict verdict;
        await using (var content = stored)
        {
            verdict = await scanner.ScanAsync(content, cancellationToken);
        }

        if (verdict == ScanVerdict.Infected)
        {
            LogInfected(logger, file.Id);
            await QuarantineAsync(file, cancellationToken);
            return;
        }

        if (file.Kind == FileKind.Video)
        {
            await ProcessVideoAsync(file, cancellationToken);
            return;
        }

        if (file.Kind != FileKind.Image)
        {
            Ensure(file.MarkAvailable(file.SizeBytes, file.ChecksumSha256, null, null, null));
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return;
        }

        ImageResult? image;
        try
        {
            await using var content = await storage.OpenReadAsync(file.StorageKey, cancellationToken);
            image = await imageProcessor.ReencodeAsync(content, file.DetectedContentType, cancellationToken);
        }
        catch (ImageProcessingException exception)
        {
            LogUndecodable(logger, exception, file.Id);
            await QuarantineAsync(file, cancellationToken);
            return;
        }

        if (image is null)
        {
            LogOverPixelCap(logger, file.Id);
            await QuarantineAsync(file, cancellationToken);
            return;
        }

        await using (image.Reencoded)
        await using (image.Thumbnail)
        {
            await StoreImageAsync(file, image, cancellationToken);
        }
    }

    /// <summary>
    /// Writes the thumbnail under a new key, then replaces the original under the file's own key (atomically, so a reader sees the old or
    /// the new bytes, never a mix), then saves the size and checksum of exactly the bytes written. If anything after the thumbnail write
    /// fails, the thumbnail is deleted (with <see cref="CancellationToken.None"/>, as the token may be the cause) and the failure rethrown;
    /// a retry processes the file again.
    /// </summary>
    private async Task StoreImageAsync(FileObject file, ImageResult image, CancellationToken cancellationToken)
    {
        var thumbnailKey = FileStorageKeys.NewFinal(timeProvider.GetUtcNow());
        await storage.WriteAsync(thumbnailKey, image.Thumbnail, cancellationToken);
        try
        {
            using var reencoded = new LimitedHashingStream(image.Reencoded, long.MaxValue);
            await storage.WriteAsync(file.StorageKey, reencoded, cancellationToken);

            Ensure(file.MarkAvailable(reencoded.BytesRead, reencoded.ChecksumHex(), image.Width, image.Height, thumbnailKey));
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            await DeleteThumbnailAsync(thumbnailKey);
            throw;
        }
    }

    /// <summary>
    /// Asks the poster generator for a still of the video and turns it into the thumbnail with the image processor; the video itself is
    /// never rewritten, so its size and checksum stay and its dimensions stay unknown. Any failure to get a usable frame (the generator
    /// throwing, an undecodable frame, a frame over the pixel cap) is logged and leaves the video available without a thumbnail; only
    /// cancellation propagates, so the outbox retries after a host shutdown. The thumbnail write and the save are outside that
    /// protection: a storage or database failure throws for a retry, and the thumbnail is deleted first.
    /// </summary>
    private async Task ProcessVideoAsync(FileObject file, CancellationToken cancellationToken)
    {
        ImageResult? frame = null;
        var overPixelCap = false;
        try
        {
            await using var poster = await videoPosterGenerator.CreatePosterAsync(file.StorageKey, file.DetectedContentType, cancellationToken);
            if (poster is not null)
            {
                frame = await imageProcessor.ReencodeAsync(poster, "image/png", cancellationToken);
                overPixelCap = frame is null;
            }
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            // Only the outbox's own cancellation (the host stops, the lease ends) propagates; an OperationCanceledException raised inside
            // the generator while the token is live is a poster failure like any other.
            LogPosterFailed(logger, exception, file.Id, Trim(exception.Message));
        }

        if (frame is null)
        {
            if (overPixelCap)
            {
                LogPosterOverPixelCap(logger, file.Id);
            }

            Ensure(file.MarkAvailable(file.SizeBytes, file.ChecksumSha256, null, null, null));
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return;
        }

        await using (frame.Reencoded)
        await using (frame.Thumbnail)
        {
            var thumbnailKey = FileStorageKeys.NewFinal(timeProvider.GetUtcNow());
            await storage.WriteAsync(thumbnailKey, frame.Thumbnail, cancellationToken);
            try
            {
                Ensure(file.MarkAvailable(file.SizeBytes, file.ChecksumSha256, null, null, thumbnailKey));
                await unitOfWork.SaveChangesAsync(cancellationToken);
            }
            catch
            {
                await DeleteThumbnailAsync(thumbnailKey);
                throw;
            }
        }
    }

    private static string Trim(string message)
    {
        const int MaxLength = 200;
        return message.Length <= MaxLength ? message : message[..MaxLength];
    }

    private async Task QuarantineAsync(FileObject file, CancellationToken cancellationToken)
    {
        Ensure(file.Quarantine());
        await unitOfWork.SaveChangesAsync(cancellationToken);
    }

    private async Task DeleteThumbnailAsync(string thumbnailKey)
    {
        try
        {
            await storage.DeleteAsync(thumbnailKey, CancellationToken.None);
        }
        catch (Exception exception)
        {
            LogCleanupFailed(logger, exception, thumbnailKey);
        }
    }

    // The status was checked to be Scanning on load, so a transition cannot fail here; if it does, the outbox should retry loudly.
    private static void Ensure(Result result)
    {
        if (result.IsFailure)
        {
            throw new InvalidOperationException($"The file could not change status: {result.Error.Code}.");
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "File {FileId} was reported infected and is quarantined")]
    private static partial void LogInfected(ILogger logger, Guid fileId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "File {FileId} has no stored blob (its upload's save outcome was ambiguous) and is quarantined")]
    private static partial void LogBlobMissing(ILogger logger, Guid fileId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image {FileId} could not be decoded and is quarantined")]
    private static partial void LogUndecodable(ILogger logger, Exception exception, Guid fileId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image {FileId} has more pixels than Files:Images:MaxPixels and is quarantined")]
    private static partial void LogOverPixelCap(ILogger logger, Guid fileId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Video {FileId} could not get a poster and stays without a thumbnail: {Reason}")]
    private static partial void LogPosterFailed(ILogger logger, Exception exception, Guid fileId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The poster frame of video {FileId} has more pixels than Files:Images:MaxPixels; the video stays without a thumbnail")]
    private static partial void LogPosterOverPixelCap(ILogger logger, Guid fileId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete thumbnail {StorageKey} of a file whose processing failed")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception, string storageKey);
}
