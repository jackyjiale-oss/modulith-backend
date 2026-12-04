using Microsoft.AspNetCore.Mvc;
using TemplateName.Application.Common.Pagination;

namespace TemplateName.Modules.Files.Endpoints;

/// <summary>
/// The query string of the owner's file list, bound with <c>[AsParameters]</c>. Without the explicit names the OpenAPI document would list
/// the parameters in PascalCase; query parameters are camelCase (docs/coding-conventions.md Section 7).
/// </summary>
internal sealed record ListFilesRequest(
    [FromQuery(Name = "pageSize")] int? PageSize,
    [FromQuery(Name = "cursor")] string? Cursor,
    [FromQuery(Name = "sort")] string? Sort,
    [FromQuery(Name = "includeTotalCount")] bool? IncludeTotalCount)
{
    internal CursorPageRequest ToPage()
        => new(PageSize ?? CursorPageRequest.DefaultPageSize, Cursor, Sort, IncludeTotalCount ?? false);
}
