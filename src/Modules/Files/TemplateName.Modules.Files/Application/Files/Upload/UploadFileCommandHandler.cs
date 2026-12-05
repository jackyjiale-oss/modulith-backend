using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TemplateName.Application.Common.Identity;
using TemplateName.Application.Common.Messaging;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Application.Inspection;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Application.Files.Upload;

/// <summary>
/// Stores an upload in one pass over its stream (spec "Upload flow"): sniffs the first bytes and checks them with
/// <see cref="FileTypePolicy"/>, refuses when the owner's quota is already used up, writes the bytes to a temporary key through a
/// <see cref="LimitedHashingStream"/> capped at the kind's size, refuses when the bytes received take the owner past the quota, moves
/// the blob to its final key and saves the row as <see cref="FileStatus.Scanning"/> with its outbox event. Nothing is stored for a
/// refused upload: any failure, exception or cancellation after the first write deletes the temporary and the final blob.
/// </summary>
internal sealed partial class UploadFileCommandHandler(
    IFileStorage storage,
    IFileObjectRepository repository,
    IUnitOfWork unitOfWork,
    ICurrentUser currentUser,
    IOptions<FilesOptions> options,
    TimeProvider timeProvider,
    ILogger<UploadFileCommandHandler> logger) : ICommandHandler<UploadFileCommand, UploadFileResponse>
{
    /// <summary>How many leading bytes are read to sniff the type (<see cref="FileTypeSniffer"/> needs far fewer).</summary>
    internal const int HeadLength = 512;

    /// <summary>The width of the <c>DeclaredContentType</c> column; a longer declared type is not kept.</summary>
    internal const int MaxDeclaredContentTypeLength = 255;

    public async Task<Result<UploadFileResponse>> HandleAsync(UploadFileCommand command, CancellationToken cancellationToken)
    {
        // The endpoint requires a signed-in caller, so a missing user is a wiring fault, not a client error.
        var ownerUserId = currentUser.UserId
            ?? throw new InvalidOperationException("An upload needs a signed-in caller; the endpoint must require authorization.");
        var settings = options.Value;

        var head = new byte[HeadLength];
        var headLength = await ReadHeadAsync(command.Content, head, cancellationToken);
        if (headLength == 0)
        {
            return Result.Failure<UploadFileResponse>(FileErrors.MalformedUpload);
        }

        // The raw name decides the extension, so sanitising cannot turn "photo.png." into an accepted ".png".
        var accepted = FileTypePolicy.Evaluate(settings, command.FileName, head.AsSpan(0, headLength));
        if (accepted.IsFailure)
        {
            return Result.Failure<UploadFileResponse>(accepted.Error);
        }

        var maxBytes = settings.Kinds[accepted.Value.Kind].MaxBytes;
        var usedBytes = await repository.GetTotalSizeByOwnerAsync(ownerUserId, cancellationToken);
        if (usedBytes >= settings.MaxBytesPerUser)
        {
            return Result.Failure<UploadFileResponse>(FileErrors.QuotaExceeded);
        }

        var temporaryKey = FileStorageKeys.NewTemporary();
        string? finalKey = null;
        var stored = false;
        try
        {
            using var content = new LimitedHashingStream(head.AsMemory(0, headLength), command.Content, maxBytes);
            try
            {
                await storage.WriteAsync(temporaryKey, content, cancellationToken);
            }
            catch (UploadTooLargeException)
            {
                return Result.Failure<UploadFileResponse>(FileErrors.TooLarge);
            }

            if (usedBytes + content.BytesRead > settings.MaxBytesPerUser)
            {
                return Result.Failure<UploadFileResponse>(FileErrors.QuotaExceeded);
            }

            var now = timeProvider.GetUtcNow();
            finalKey = FileStorageKeys.NewFinal(now);
            await storage.MoveAsync(temporaryKey, finalKey, cancellationToken);

            var created = FileObject.Create(
                ownerUserId,
                finalKey,
                FileNames.Sanitise(command.FileName),
                UsableDeclaredContentType(command.DeclaredContentType),
                accepted.Value.ContentType,
                accepted.Value.Kind,
                content.BytesRead,
                content.ChecksumHex(),
                now);
            if (created.IsFailure)
            {
                return Result.Failure<UploadFileResponse>(created.Error);
            }

            repository.Add(created.Value);
            await unitOfWork.SaveChangesAsync(cancellationToken);
            stored = true;

            return new UploadFileResponse(created.Value.Id, created.Value.Status.ToString());
        }
        finally
        {
            if (!stored)
            {
                await DeleteBlobsAsync(temporaryKey, finalKey);
            }
        }
    }

    /// <summary>Reads until <paramref name="head"/> is full or the content ends; returns how many bytes it holds.</summary>
    private static async Task<int> ReadHeadAsync(Stream content, byte[] head, CancellationToken cancellationToken)
    {
        var length = 0;
        while (length < head.Length)
        {
            var read = await content.ReadAsync(head.AsMemory(length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            length += read;
        }

        return length;
    }

    /// <summary>The client's media type if it fits its column and holds no control characters; otherwise <see langword="null"/>.</summary>
    private static string? UsableDeclaredContentType(string? declared) =>
        string.IsNullOrWhiteSpace(declared) || declared.Length > MaxDeclaredContentTypeLength || declared.Any(char.IsControl)
            ? null
            : declared;

    /// <summary>
    /// Removes whatever the failed upload left. It runs with <see cref="CancellationToken.None"/> because the request's token may be the
    /// reason for the failure; a delete that fails is logged and not rethrown, so the original failure is what the caller sees, and the
    /// cleanup job removes a temporary blob left behind.
    /// </summary>
    private async Task DeleteBlobsAsync(string temporaryKey, string? finalKey)
    {
        string[] keys = finalKey is null ? [temporaryKey] : [temporaryKey, finalKey];
        foreach (var key in keys)
        {
            try
            {
                await storage.DeleteAsync(key, CancellationToken.None);
            }
            catch (Exception exception)
            {
                LogCleanupFailed(logger, exception, key);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete blob {StorageKey} of a failed upload")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception, string storageKey);
}
