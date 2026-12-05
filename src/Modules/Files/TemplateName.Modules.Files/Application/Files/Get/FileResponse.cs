namespace TemplateName.Modules.Files.Application.Files.Get;

/// <summary>
/// A file's metadata as its owner reads it. <see cref="ContentType"/> is the type the module detected, never the one the client declared;
/// <see cref="Kind"/> and <see cref="Status"/> are the names of <c>FileKind</c> and <c>FileStatus</c>. Where the bytes are stored is never
/// part of it.
/// </summary>
internal sealed record FileResponse(
    Guid Id,
    string FileName,
    string ContentType,
    string Kind,
    string Status,
    long SizeBytes,
    string ChecksumSha256,
    int? Width,
    int? Height,
    bool HasThumbnail,
    DateTime CreatedAt)
{
    internal static FileResponse From(FileRow row) => new(
        row.Id,
        row.OriginalFileName,
        row.DetectedContentType,
        row.Kind.ToString(),
        row.Status.ToString(),
        row.SizeBytes,
        row.ChecksumSha256,
        row.Width,
        row.Height,
        row.HasThumbnail,
        row.CreatedAt);
}
