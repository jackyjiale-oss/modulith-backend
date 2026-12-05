using Dapper;
using TemplateName.Application.Common.Data;
using TemplateName.Application.Common.Messaging;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Application.Files.Get;

/// <summary>
/// Reads one of the caller's files. Another user's file, a deleted one and one that never existed all answer <c>files.not_found</c>, so the
/// answer never tells whether an id exists.
/// </summary>
internal sealed class GetFileQueryHandler(IDbConnectionFactory connectionFactory) : IQueryHandler<GetFileQuery, FileResponse>
{
    // Dapper bypasses the EF Core soft-delete filter, so the query repeats it (ADR 0006); the owner is part of the query, not checked after.
    private const string Sql = $"""
        SELECT {FileRow.Columns}
        FROM [files].[FileObjects]
        WHERE Id = @Id AND OwnerUserId = @OwnerUserId AND IsDeleted = 0
        """;

    public async Task<Result<FileResponse>> HandleAsync(GetFileQuery query, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<FileRow>(
            new CommandDefinition(Sql, new { Id = query.FileId, query.OwnerUserId }, cancellationToken: cancellationToken));

        return row is null
            ? Result.Failure<FileResponse>(FileErrors.NotFound(query.FileId))
            : FileResponse.From(row.AsUtc());
    }
}
