using System.Globalization;
using TemplateName.Application.Common.Data;
using TemplateName.Application.Common.Messaging;
using TemplateName.Application.Common.Pagination;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Application.Files.List;

/// <summary>Pages the caller's own files; the owner is a condition of the query, so another user's file is never read.</summary>
internal sealed class ListFilesQueryHandler(IDbConnectionFactory connectionFactory)
    : IQueryHandler<ListFilesQuery, CursorPage<FileListItemResponse>>
{
    public async Task<Result<CursorPage<FileListItemResponse>>> HandleAsync(ListFilesQuery query, CancellationToken cancellationToken)
    {
        var page = await FilePages.ReadAsync(
            connectionFactory,
            "OwnerUserId = @OwnerUserId",
            new { query.OwnerUserId },
            string.Create(CultureInfo.InvariantCulture, $"ownerUserId={query.OwnerUserId}"),
            query.Page,
            cancellationToken);

        return page.IsSuccess ? FilePages.Map(page.Value, FileListItemResponse.From) : page.Error;
    }
}
