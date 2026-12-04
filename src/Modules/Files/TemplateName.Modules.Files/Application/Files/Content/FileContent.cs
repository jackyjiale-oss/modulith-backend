using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Application.Files.Content;

/// <summary>
/// An opened blob ready to be sent: <see cref="Content"/> is seekable and the receiver disposes it. <see cref="ContentType"/> is the detected
/// type (or the thumbnail type), never the client's; <see cref="FileName"/> is the stored display name; <see cref="ChecksumSha256"/> is the
/// SHA-256 of the file's stored bytes, which never change, so it identifies this version of the content and the thumbnail made from it.
/// </summary>
internal sealed record FileContent(Stream Content, string ContentType, string FileName, FileKind Kind, string ChecksumSha256);
