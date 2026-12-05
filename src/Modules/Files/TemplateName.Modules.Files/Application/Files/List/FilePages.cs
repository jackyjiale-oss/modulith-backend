using Dapper;
using TemplateName.Application.Common.Data;
using TemplateName.Application.Common.Pagination;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Application.Files.List;

/// <summary>
/// Pages <c>files.FileObjects</c> by keyset (ADR 0010) for both file lists. The SQL is assembled only from constants, the caller's filter
/// (itself built from constants, with every value a parameter) and <see cref="KeysetQuery"/> clauses, whose column names come from
/// <see cref="FileSortFields"/>.
/// </summary>
internal static class FilePages
{
    /// <summary>
    /// One page of the rows matching <paramref name="filter"/> (a SQL condition over <paramref name="filterParameters"/>), which always
    /// adds <c>IsDeleted = 0</c>: Dapper bypasses the EF Core soft-delete filter (ADR 0006). <paramref name="canonicalFilter"/> names
    /// the filter's values, so a cursor cannot be reused under another filter.
    /// </summary>
    public static async Task<Result<CursorPage<FileRow>>> ReadAsync(
        IDbConnectionFactory connectionFactory,
        string filter,
        object? filterParameters,
        string canonicalFilter,
        CursorPageRequest page,
        CancellationToken cancellationToken)
    {
        var sortResult = SortSpecification.Parse(page.Sort, FileSortFields.Allowed, FileSortFields.Id, FileSortFields.Default);
        if (sortResult.IsFailure)
        {
            return sortResult.Error;
        }

        var sort = sortResult.Value;
        var filterHash = CursorCodec.ComputeFilterHash(canonicalFilter);

        Cursor? cursor = null;
        if (!string.IsNullOrEmpty(page.Cursor))
        {
            var cursorResult = CursorCodec.Decode(page.Cursor, sort, filterHash);
            if (cursorResult.IsFailure)
            {
                return cursorResult.Error;
            }

            cursor = cursorResult.Value;
        }

        var keyset = KeysetSqlBuilder.Build(sort, cursor, page.PageSize);
        var parameters = keyset.Parameters;
        parameters.AddDynamicParams(filterParameters);
        parameters.Add("Take", keyset.Take);

        var where = $"IsDeleted = 0 AND {filter}";
        var pageSql = $"""
            SELECT TOP (@Take) {FileRow.Columns}
            FROM [files].[FileObjects]
            WHERE {where} AND {keyset.WhereClause}
            ORDER BY {keyset.OrderByClause}
            """;

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<FileRow>(new CommandDefinition(pageSql, parameters, cancellationToken: cancellationToken));

        long? totalCount = null;
        if (page.IncludeTotalCount)
        {
            var countSql = $"SELECT COUNT_BIG(*) FROM [files].[FileObjects] WHERE {where}";
            totalCount = await connection.ExecuteScalarAsync<long>(new CommandDefinition(countSql, parameters, cancellationToken: cancellationToken));
        }

        var items = rows.Select(row => row.AsUtc()).ToList();

        return CursorPageBuilder.Build(
            items,
            keyset,
            cursor,
            sort,
            filterHash,
            item => [.. sort.Terms.Select(term => FileSortFields.ValueOf(item, term.Field))],
            totalCount);
    }

    /// <summary><paramref name="page"/> with each row turned into <typeparamref name="TItem"/>; the cursors and the count are kept.</summary>
    public static CursorPage<TItem> Map<TItem>(CursorPage<FileRow> page, Func<FileRow, TItem> map)
    {
        ArgumentNullException.ThrowIfNull(page);
        return new CursorPage<TItem>([.. page.Items.Select(map)], page.PageSize, page.NextCursor, page.PreviousCursor, page.TotalCount);
    }
}
