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
/// <see cref="FileStatus.Quarantined"/>. Delivery is at least once, so a file that is gone (deleted) or no longer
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete thumbnail {StorageKey} of an image whose processing failed")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception, string storageKey);
}
