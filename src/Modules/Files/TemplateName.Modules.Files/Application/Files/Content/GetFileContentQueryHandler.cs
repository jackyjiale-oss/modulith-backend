using Dapper;
using Microsoft.Extensions.Logging;
using TemplateName.Application.Common.Data;
using TemplateName.Application.Common.Messaging;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Application.Processing;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Application.Files.Content;

/// <summary>
/// Opens one of the caller's files, or its thumbnail. Another user's file, a deleted one and one that never existed all answer
/// <c>files.not_found</c>; a file still <c>Scanning</c> or <c>Quarantined</c> answers <c>files.not_available</c>; a file without a thumbnail
/// answers <c>files.not_found</c> for it. A blob missing from the store for an available row is a storage fault: it is logged as an error
/// and answers <c>files.not_found</c> rather than failing the request.
/// </summary>
internal sealed partial class GetFileContentQueryHandler(
    IDbConnectionFactory connectionFactory,
    IFileStorage storage,
    IImageProcessor imageProcessor,
    ILogger<GetFileContentQueryHandler> logger) : IQueryHandler<GetFileContentQuery, FileContent>
{
    // Dapper bypasses the EF Core soft-delete filter, so the query repeats it (ADR 0006); the owner is part of the query, not checked after.
    private const string Sql = """
        SELECT StorageKey, ThumbnailStorageKey, OriginalFileName, DetectedContentType, Kind, Status, ChecksumSha256
        FROM [files].[FileObjects]
        WHERE Id = @Id AND OwnerUserId = @OwnerUserId AND IsDeleted = 0
        """;

    public async Task<Result<FileContent>> HandleAsync(GetFileContentQuery query, CancellationToken cancellationToken)
    {
        ContentRow? row;
        await using (var connection = await connectionFactory.OpenConnectionAsync(cancellationToken))
        {
            row = await connection.QuerySingleOrDefaultAsync<ContentRow>(
                new CommandDefinition(Sql, new { Id = query.FileId, query.OwnerUserId }, cancellationToken: cancellationToken));
        }

        if (row is null)
        {
            return Result.Failure<FileContent>(FileErrors.NotFound(query.FileId));
        }

        if (row.Status != FileStatus.Available)
        {
            return Result.Failure<FileContent>(FileErrors.NotAvailable);
        }

        var key = query.Thumbnail ? row.ThumbnailStorageKey : row.StorageKey;
        if (key is null)
        {
            return Result.Failure<FileContent>(FileErrors.NotFound(query.FileId));
        }

        Stream content;
        try
        {
            content = await storage.OpenReadAsync(key, cancellationToken);
        }
        catch (FileNotFoundException exception)
        {
            LogBlobMissing(logger, exception, query.FileId, key);
            return Result.Failure<FileContent>(FileErrors.NotFound(query.FileId));
        }

        var contentType = query.Thumbnail ? imageProcessor.ThumbnailContentType : row.DetectedContentType;
        return new FileContent(content, contentType, row.OriginalFileName, row.Kind, row.ChecksumSha256);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "File {FileId} is available but its blob {StorageKey} is missing from the store")]
    private static partial void LogBlobMissing(ILogger logger, Exception exception, Guid fileId, string storageKey);

    /// <summary>The columns of <see cref="Sql"/>, in order, which Dapper binds to the constructor by position.</summary>
    private sealed record ContentRow(
        string StorageKey,
        string? ThumbnailStorageKey,
        string OriginalFileName,
        string DetectedContentType,
        FileKind Kind,
        FileStatus Status,
        string ChecksumSha256);
}
