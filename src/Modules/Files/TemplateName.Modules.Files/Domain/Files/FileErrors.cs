using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Domain.Files;

/// <summary>The module's errors. Each code has a message in <c>Resources/FilesErrorMessages.resx</c> and its translations.</summary>
internal static class FileErrors
{
    public static readonly Error TooLarge = Error.PayloadTooLarge(
        "files.too_large",
        "The file is larger than the size allowed for its type.");

    public static readonly Error TypeNotAllowed = Error.UnsupportedMediaType(
        "files.type_not_allowed",
        "This type of file is not allowed.");

    public static readonly Error ContentMismatch = Error.UnsupportedMediaType(
        "files.content_mismatch",
        "The content of the file does not match its file name extension.");

    public static readonly Error MalformedUpload = Error.Validation(
        "files.malformed_upload",
        "The upload must contain exactly one non-empty file.");

    public static readonly Error QuotaExceeded = Error.Conflict(
        "files.quota_exceeded",
        "Storing this file would exceed your storage quota.");

    public static readonly Error NotAvailable = Error.Conflict(
        "files.not_available",
        "The file is not available.");

    public static readonly Error NotScanning = Error.Conflict(
        "files.not_scanning",
        "The file is no longer being processed.");

    public static Error NotFound(Guid id) =>
        Error.NotFound("files.not_found", $"File '{id}' was not found.")
        with
        {
            Parameters = new Dictionary<string, object?> { ["id"] = id },
        };
}
