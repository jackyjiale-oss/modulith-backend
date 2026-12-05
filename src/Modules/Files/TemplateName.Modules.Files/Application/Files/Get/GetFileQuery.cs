using TemplateName.Application.Common.Messaging;

namespace TemplateName.Modules.Files.Application.Files.Get;

/// <summary>The metadata of <paramref name="FileId"/>, if <paramref name="OwnerUserId"/> owns it and it is not deleted.</summary>
internal sealed record GetFileQuery(Guid FileId, Guid OwnerUserId) : IQuery<FileResponse>;
