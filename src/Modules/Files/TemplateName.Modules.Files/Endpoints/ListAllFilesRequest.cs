using Microsoft.AspNetCore.Mvc;
using TemplateName.Application.Common.Pagination;
using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Endpoints;

/// <summary>The query string of the administrators' file list: the owner's paging plus the <c>ownerUserId</c> and <c>status</c> filters.</summary>
internal sealed record ListAllFilesRequest(
    [FromQuery(Name = "ownerUserId")] Guid? OwnerUserId,
    [FromQuery(Name = "status")] FileStatus? Status,
    [FromQuery(Name = "pageSize")] int? PageSize,
    [FromQuery(Name = "cursor")] string? Cursor,
    [FromQuery(Name = "sort")] string? Sort,
    [FromQuery(Name = "includeTotalCount")] bool? IncludeTotalCount)
{
    internal CursorPageRequest ToPage()
        => new(PageSize ?? CursorPageRequest.DefaultPageSize, Cursor, Sort, IncludeTotalCount ?? false);
}
