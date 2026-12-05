using TemplateName.Application.Common.Messaging;
using TemplateName.Application.Common.Pagination;

namespace TemplateName.Modules.Files.Application.Files.List;

/// <summary>A page of <paramref name="OwnerUserId"/>'s files that are not deleted.</summary>
internal sealed record ListFilesQuery(Guid OwnerUserId, CursorPageRequest Page) : IQuery<CursorPage<FileListItemResponse>>;
