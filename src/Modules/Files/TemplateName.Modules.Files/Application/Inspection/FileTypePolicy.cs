using TemplateName.Modules.Files.Domain.Files;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Application.Inspection;

/// <summary>A file whose extension, content and the configured allowlist agree. Every value comes from the allowlisted type, none from the client.</summary>
/// <param name="Kind">The kind the type belongs to, which decides its size limit.</param>
/// <param name="ContentType">The canonical media type to store and to serve.</param>
/// <param name="Extension">The extension, lower case without a dot.</param>
internal sealed record AcceptedFile(FileKind Kind, string ContentType, string Extension);

/// <summary>
/// Decides whether an upload may be stored: the extension of its name, the type sniffed from its first bytes and the allowlist in
/// <see cref="FilesOptions"/> must all agree (spec "Upload flow", steps 2 and 3).
/// </summary>
internal static class FileTypePolicy
{
    /// <summary>
    /// Every extension this module can check against its content, with the kind it belongs to and the family the sniff must find. An
    /// extension outside this table is refused even when an operator listed it, which is also what keeps <c>svg</c> and <c>html</c> out: nothing
    /// here is script-capable, and the configuration cannot add one. Office files (<c>docx</c>, <c>xlsx</c>) are zip containers, so they are
    /// accepted on the extension plus the zip signature, a shallow check.
    /// </summary>
    private static readonly Dictionary<string, KnownType> Known = new(StringComparer.Ordinal)
    {
        ["jpg"] = new(FileKind.Image, "jpeg", "image/jpeg"),
        ["jpeg"] = new(FileKind.Image, "jpeg", "image/jpeg"),
        ["png"] = new(FileKind.Image, "png", "image/png"),
        ["webp"] = new(FileKind.Image, "webp", "image/webp"),
        ["gif"] = new(FileKind.Image, "gif", "image/gif"),
        ["pdf"] = new(FileKind.Document, "pdf", "application/pdf"),
        ["docx"] = new(FileKind.Document, "zip", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
        ["xlsx"] = new(FileKind.Document, "zip", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        ["csv"] = new(FileKind.Document, "text", "text/csv"),
        ["txt"] = new(FileKind.Document, "text", "text/plain"),
        ["mp4"] = new(FileKind.Video, "mp4", "video/mp4"),
        ["webm"] = new(FileKind.Video, "webm", "video/webm"),
    };

    /// <summary>
    /// Checks <paramref name="fileName"/> and the first bytes of the file against the allowlist. Fails with
    /// <see cref="FileErrors.TypeNotAllowed"/> when the extension is missing, not allowlisted or cannot be checked by content, and with
    /// <see cref="FileErrors.ContentMismatch"/> when the bytes are another type (or none) than the extension says.
    /// </summary>
    public static Result<AcceptedFile> Evaluate(FilesOptions options, string fileName, ReadOnlySpan<byte> head)
    {
        var extension = ExtensionOf(fileName);
        if (extension is null || !Known.TryGetValue(extension, out var known) || !IsAllowlisted(options, known.Kind, extension))
        {
            return FileErrors.TypeNotAllowed;
        }

        var sniffed = FileTypeSniffer.Detect(head);
        if (!sniffed.Recognised || !string.Equals(sniffed.Family, known.Family, StringComparison.Ordinal))
        {
            return FileErrors.ContentMismatch;
        }

        return new AcceptedFile(known.Kind, known.ContentType, extension);
    }

    private static bool IsAllowlisted(FilesOptions options, FileKind kind, string extension) =>
        options.Kinds.TryGetValue(kind, out var kindOptions)
        && kindOptions?.Extensions is { } allowed
        && allowed.Contains(extension, StringComparer.OrdinalIgnoreCase);

    /// <summary>The last extension of the last path segment, lower case without the dot; <see langword="null"/> when there is none.</summary>
    private static string? ExtensionOf(string fileName)
    {
        var name = fileName.AsSpan();
        name = name[(name.LastIndexOfAny('/', '\\') + 1)..];
        var dot = name.LastIndexOf('.');
        if (dot < 0 || dot == name.Length - 1)
        {
            return null;
        }

        return name[(dot + 1)..].ToString().ToLowerInvariant();
    }

    private sealed record KnownType(FileKind Kind, string Family, string ContentType);
}
