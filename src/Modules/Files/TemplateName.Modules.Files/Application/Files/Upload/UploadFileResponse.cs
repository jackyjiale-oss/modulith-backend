namespace TemplateName.Modules.Files.Application.Files.Upload;

/// <summary>The stored file: its id and its status name, <c>Scanning</c> until processing ends.</summary>
internal sealed record UploadFileResponse(Guid Id, string Status);
