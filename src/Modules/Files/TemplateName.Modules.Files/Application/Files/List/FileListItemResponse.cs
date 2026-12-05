namespace TemplateName.Modules.Files.Application.Files.List;

/// <summary>A file as the owner's list shows it: the metadata without the checksum, which the single-file read returns.</summary>
internal sealed record FileListItemResponse(
    Guid Id,
    string FileName,
    string ContentType,
    string Kind,
    string Status,
    long SizeBytes,
    int? Width,
    int? Height,
    bool HasThumbnail,
    DateTime CreatedAt)
{
    internal static FileListItemResponse From(FileRow row) => new(
        row.Id,
        row.OriginalFileName,
        row.DetectedContentType,
        row.Kind.ToString(),
        row.Status.ToString(),
        row.SizeBytes,
        row.Width,
        row.Height,
        row.HasThumbnail,
        row.CreatedAt);
}
