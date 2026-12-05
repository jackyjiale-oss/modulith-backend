using TemplateName.Modules.Files.Application.Files;

namespace TemplateName.Modules.Files.Application.Admin.Files.List;

/// <summary>A file as the administrators' list shows it: the owner's list item and whose file it is.</summary>
internal sealed record AdminFileListItemResponse(
    Guid Id,
    Guid OwnerUserId,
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
    internal static AdminFileListItemResponse From(FileRow row) => new(
        row.Id,
        row.OwnerUserId,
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
