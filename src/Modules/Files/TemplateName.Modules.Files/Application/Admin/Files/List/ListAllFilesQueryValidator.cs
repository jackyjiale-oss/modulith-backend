using FluentValidation;
using TemplateName.Application.Common.Pagination;

namespace TemplateName.Modules.Files.Application.Admin.Files.List;

internal sealed class ListAllFilesQueryValidator : AbstractValidator<ListAllFilesQuery>
{
    public ListAllFilesQueryValidator()
    {
        // Reported under the query-string name (errors.pageSize), not the nested property path (page.pageSize).
        RuleFor(query => query.Page.PageSize)
            .InclusiveBetween(1, CursorPageRequest.MaxPageSize)
            .OverridePropertyName(nameof(CursorPageRequest.PageSize));
    }
}
