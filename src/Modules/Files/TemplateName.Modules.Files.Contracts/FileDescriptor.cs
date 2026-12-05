namespace TemplateName.Modules.Files.Contracts;

/// <summary>What another module may know about a file it attaches: enough to show it and to link to its download.</summary>
/// <param name="Id">The file id; pass it to the Files endpoints (<c>GET /api/v1/files/{id}</c> and <c>/content</c>) to read it.</param>
/// <param name="FileName">The sanitised name stored for display; never a path.</param>
/// <param name="ContentType">The type the Files module detected from the bytes, never the one the client declared.</param>
/// <param name="SizeBytes">The size of the stored bytes.</param>
public sealed record FileDescriptor(Guid Id, string FileName, string ContentType, long SizeBytes);
