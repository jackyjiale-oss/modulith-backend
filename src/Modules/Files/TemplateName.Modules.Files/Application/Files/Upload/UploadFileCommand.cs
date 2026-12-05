using TemplateName.Application.Common.Messaging;

namespace TemplateName.Modules.Files.Application.Files.Upload;

/// <summary>
/// Stores one uploaded file for the caller. <paramref name="Content"/> is read once, forward only, and never disposed here: the caller
/// (the endpoint, which reads the multipart section) owns it.
/// </summary>
/// <param name="Content">The bytes of the file as they arrive.</param>
/// <param name="FileName">The name the client sent; its extension is checked against the content and a sanitised copy is kept for display.</param>
/// <param name="DeclaredContentType">The media type the client sent, kept for reference only and never trusted.</param>
internal sealed record UploadFileCommand(Stream Content, string FileName, string? DeclaredContentType) : ICommand<UploadFileResponse>;
