using TemplateName.Application.Common.Messaging;

namespace TemplateName.Modules.Files.Application.Files.Content;

/// <summary>
/// Opens the bytes of <paramref name="FileId"/> (its thumbnail when <paramref name="Thumbnail"/> is set), if <paramref name="OwnerUserId"/>
/// owns it, it is not deleted and it is <c>Available</c>.
/// </summary>
internal sealed record GetFileContentQuery(Guid FileId, Guid OwnerUserId, bool Thumbnail) : IQuery<FileContent>;
