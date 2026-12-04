using Dapper;
using TemplateName.Application.Common.Data;
using TemplateName.Modules.Files.Contracts;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Application;

/// <summary>
/// The Files module's answer to <see cref="IFileDirectory"/>: a file is usable by a module only while it exists, is not deleted, belongs to
/// the requesting user and is <see cref="FileStatus.Available"/>. Every other case, whichever the reason, is the same
/// <c>files.not_found</c>, so the answer is no oracle for another user's ids or for a file's processing state.
/// </summary>
internal sealed class FileDirectory(IDbConnectionFactory connectionFactory) : IFileDirectory
{
    // Dapper bypasses the EF Core soft-delete filter, so the query repeats it (ADR 0006); owner and status are part of the query.
    private const string Sql = """
        SELECT Id, OriginalFileName AS FileName, DetectedContentType AS ContentType, SizeBytes
        FROM [files].[FileObjects]
        WHERE Id = @Id AND OwnerUserId = @OwnerUserId AND Status = @Available AND IsDeleted = 0
        """;

    public async Task<Result<FileDescriptor>> GetUsableAsync(Guid fileId, Guid requestingUserId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<DescriptorRow>(
            new CommandDefinition(
                Sql,
                new { Id = fileId, OwnerUserId = requestingUserId, Available = FileStatus.Available },
                cancellationToken: cancellationToken));

        return row is null
            ? Result.Failure<FileDescriptor>(FileErrors.NotFound(fileId))
            : new FileDescriptor(row.Id, row.FileName, row.ContentType, row.SizeBytes);
    }

    private sealed record DescriptorRow(Guid Id, string FileName, string ContentType, long SizeBytes);
}
