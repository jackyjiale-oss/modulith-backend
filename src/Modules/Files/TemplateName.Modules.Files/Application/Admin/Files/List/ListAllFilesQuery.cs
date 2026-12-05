using TemplateName.Application.Common.Messaging;
using TemplateName.Application.Common.Pagination;
using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Application.Admin.Files.List;

/// <summary>A page of every user's files that are not deleted, optionally only one owner's and/or one status.</summary>
internal sealed record ListAllFilesQuery(Guid? OwnerUserId, FileStatus? Status, CursorPageRequest Page)
    : IQuery<CursorPage<AdminFileListItemResponse>>;
