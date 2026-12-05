using System.Globalization;
using Dapper;
using TemplateName.Application.Common.Data;
using TemplateName.Application.Common.Messaging;
using TemplateName.Application.Common.Pagination;
using TemplateName.Modules.Files.Application.Files.List;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Application.Admin.Files.List;

/// <summary>Pages every user's files for the holders of <c>files.files.view</c>, with the same sorts and cursors as the owner's list.</summary>
internal sealed class ListAllFilesQueryHandler(IDbConnectionFactory connectionFactory)
    : IQueryHandler<ListAllFilesQuery, CursorPage<AdminFileListItemResponse>>
{
    public async Task<Result<CursorPage<AdminFileListItemResponse>>> HandleAsync(ListAllFilesQuery query, CancellationToken cancellationToken)
    {
        // Only constant conditions are joined; every value is a parameter.
        var filter = "1 = 1";
        var parameters = new DynamicParameters();
        if (query.OwnerUserId is { } ownerUserId)
        {
            filter += " AND OwnerUserId = @OwnerUserId";
            parameters.Add("OwnerUserId", ownerUserId);
        }

        if (query.Status is { } status)
        {
            filter += " AND Status = @Status";
            parameters.Add("Status", (byte)status);
        }

        var page = await FilePages.ReadAsync(
            connectionFactory,
            filter,
            parameters,
            string.Create(CultureInfo.InvariantCulture, $"ownerUserId={query.OwnerUserId};status={query.Status}"),
            query.Page,
            cancellationToken);

        return page.IsSuccess ? FilePages.Map(page.Value, AdminFileListItemResponse.From) : page.Error;
    }
}
