using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Application.Files;

/// <summary>
/// A file as the read queries load it with Dapper, before it becomes a response. <see cref="Columns"/> selects exactly these values in this
/// order, which Dapper binds to the constructor by position. The storage keys are never read: only whether a thumbnail exists.
/// </summary>
internal sealed record FileRow(
    Guid Id,
    Guid OwnerUserId,
    string OriginalFileName,
    string DetectedContentType,
    FileKind Kind,
    FileStatus Status,
    long SizeBytes,
    string ChecksumSha256,
    int? Width,
    int? Height,
    bool HasThumbnail,
    DateTime CreatedAt)
{
    /// <summary>The select list of a <see cref="FileRow"/>, from <c>files.FileObjects</c>.</summary>
    internal const string Columns = """
        Id, OwnerUserId, OriginalFileName, DetectedContentType, Kind, Status, SizeBytes, ChecksumSha256, Width, Height,
        CAST(CASE WHEN ThumbnailStorageKey IS NULL THEN 0 ELSE 1 END AS bit) AS HasThumbnail, CreatedAt
        """;

    /// <summary>
    /// This row with <see cref="CreatedAt"/> marked as UTC: <c>datetime2</c> reads back as <see cref="DateTimeKind.Unspecified"/>, while the
    /// column holds UTC. The cursor keys are taken from these values, so they carry exactly what SQL Server stored.
    /// </summary>
    internal FileRow AsUtc() => this with { CreatedAt = DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc) };
}
