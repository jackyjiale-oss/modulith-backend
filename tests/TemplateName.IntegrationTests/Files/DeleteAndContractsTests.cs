using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TemplateName.Infrastructure.Common.Outbox;
using TemplateName.IntegrationTests.Infrastructure;
using TemplateName.Modules.Audit.Domain.Trails;
using TemplateName.Modules.Audit.Infrastructure.Persistence;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Contracts;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Domain.Files.Events;
using TemplateName.Modules.Files.Infrastructure.Persistence;
using TemplateName.SharedKernel;
using TemplateName.SharedKernel.Auditing;

namespace TemplateName.IntegrationTests.Files;

/// <summary>
/// Deleting a file (the owner, or a holder of <c>files.files.delete</c>), the integration event that tells other modules, and
/// <see cref="IFileDirectory"/>, the lookup they attach files through. Rows are seeded directly in the status a test needs.
/// </summary>
public sealed class DeleteAndContractsTests(IntegrationTestWebAppFactory factory) : IntegrationTestBase(factory)
{
    private const string Route = "/api/v1/files";
    private const string DeletePermission = "files.files.delete";

    private static readonly byte[] Bytes = [.. Enumerable.Range(0, 100).Select(value => (byte)value)];

    [Fact]
    public async Task Owner_deletes_and_the_file_disappears()
    {
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId);
        var kept = await SeedAsync(owner.UserId);

        using var response = await Client.DeleteAsync($"{Route}/{file.Id}", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBeEmpty();
        foreach (var path in new[] { $"{Route}/{file.Id}", $"{Route}/{file.Id}/content", $"{Route}/{file.Id}/thumbnail" })
        {
            using var gone = await Client.GetAsync(path, Ct);
            await ShouldBeProblemAsync(gone, HttpStatusCode.NotFound, "files.not_found");
        }

        using var list = await Client.GetAsync(Route, Ct);
        var ids = (await list.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetGuid());
        ids.ShouldBe([kept.Id]);

        // A soft delete: the row stays for the retention window, and the blob is not touched here (the cleanup job reclaims it).
        var stored = await FindIncludingDeletedAsync(file.Id);
        stored.IsDeleted.ShouldBeTrue();
        stored.DeletedBy.ShouldBe(owner.UserId);
        File.Exists(Path.Combine(Factory.FilesRootPath, file.StorageKey)).ShouldBeTrue();
        await using var scope = Factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IFileObjectRepository>().GetTotalSizeByOwnerAsync(owner.UserId, Ct)).ShouldBe(Bytes.Length);
    }

    [Fact]
    public async Task Admin_with_permission_deletes_another_users_file()
    {
        var owner = Guid.NewGuid();
        var file = await SeedAsync(owner);
        var admin = await SignInAsync(DeletePermission);

        using var response = await Client.DeleteAsync($"{Route}/{file.Id}", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var stored = await FindIncludingDeletedAsync(file.Id);
        stored.IsDeleted.ShouldBeTrue();
        stored.DeletedBy.ShouldBe(admin.UserId);
        stored.OwnerUserId.ShouldBe(owner);
    }

    [Fact]
    public async Task Another_user_without_permission_gets_404_and_the_file_survives()
    {
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId);
        await SignInAsync();

        using var response = await Client.DeleteAsync($"{Route}/{file.Id}", Ct);
        using var unknown = await Client.DeleteAsync($"{Route}/{Guid.NewGuid()}", Ct);

        // The same answer as an id that never existed.
        await ShouldBeProblemAsync(response, HttpStatusCode.NotFound, "files.not_found");
        await ShouldBeProblemAsync(unknown, HttpStatusCode.NotFound, "files.not_found");
        (await FindIncludingDeletedAsync(file.Id)).IsDeleted.ShouldBeFalse();
        await DispatchFilesOutboxAsync();
        Factory.IntegrationEvents.Events.OfType<FileDeletedIntegrationEvent>().ShouldBeEmpty();
    }

    [Fact]
    public async Task Second_delete_returns_404()
    {
        var owner = await SignInAsync(DeletePermission);
        var file = await SeedAsync(owner.UserId);

        using var first = await Client.DeleteAsync($"{Route}/{file.Id}", Ct);
        using var second = await Client.DeleteAsync($"{Route}/{file.Id}", Ct);

        first.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ShouldBeProblemAsync(second, HttpStatusCode.NotFound, "files.not_found");

        // Not even a permission holder reaches a deleted file, so the event is raised once.
        await DispatchFilesOutboxAsync();
        Factory.IntegrationEvents.Events.OfType<FileDeletedIntegrationEvent>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Anonymous_delete_returns_401()
    {
        var file = await SeedAsync(Guid.NewGuid());

        using var response = await Client.DeleteAsync($"{Route}/{file.Id}", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await FindIncludingDeletedAsync(file.Id)).IsDeleted.ShouldBeFalse();
    }

    [Fact]
    public async Task Delete_raises_the_integration_event_once()
    {
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId);
        using var response = await Client.DeleteAsync($"{Route}/{file.Id}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // Nothing is published inside the request: the outbox does it.
        Factory.IntegrationEvents.Events.OfType<FileDeletedIntegrationEvent>().ShouldBeEmpty();
        await DispatchFilesOutboxAsync();
        await DispatchFilesOutboxAsync();

        var published = Factory.IntegrationEvents.Events.OfType<FileDeletedIntegrationEvent>().ShouldHaveSingleItem();
        published.FileId.ShouldBe(file.Id);
        published.OwnerUserId.ShouldBe(owner.UserId);
        var message = await OutboxMessageAsync<FileDeletedDomainEvent>();
        message.ProcessedAt.ShouldNotBeNull();
        published.Id.ShouldBe(message.Id);
        published.OccurredAt.ShouldBe(new DateTimeOffset(DateTime.SpecifyKind(message.OccurredAt, DateTimeKind.Utc)));
    }

    [Fact]
    public async Task Delete_writes_a_soft_delete_audit_change_set()
    {
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId);
        using var response = await Client.DeleteAsync($"{Route}/{file.Id}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await DispatchFilesOutboxAsync();

        await using var scope = Factory.Services.CreateAsyncScope();
        var trails = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Set<AuditTrail>().AsNoTracking()
            .Where(trail => trail.EntityType == nameof(FileObject) && trail.EntityId == file.Id.ToString())
            .ToListAsync(Ct);
        var deleted = trails.Where(trail => trail.Action == EntityChangeAction.SoftDeleted).ShouldHaveSingleItem();
        deleted.UserId.ShouldBe(owner.UserId);
        var changes = JsonDocument.Parse(deleted.Changes).RootElement;
        changes.EnumerateObject().ShouldBeEmpty("the soft-delete columns are not audited fields: the action itself is the record");
    }

    [Fact]
    public async Task GetUsable_returns_the_file_only_when_available_and_owned()
    {
        var owner = Guid.NewGuid();
        var file = await SeedAsync(owner, fileName: "report.pdf", contentType: "application/pdf", kind: FileKind.Document);

        var result = await GetUsableAsync(file.Id, owner);

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe(new FileDescriptor(file.Id, "report.pdf", "application/pdf", Bytes.Length));
    }

    [Fact]
    public async Task GetUsable_hides_scanning_quarantined_deleted_and_foreign_files()
    {
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var scanning = await SeedAsync(owner, FileStatus.Scanning);
        var quarantined = await SeedAsync(owner, FileStatus.Quarantined);
        var deleted = await SeedAsync(owner);
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Database
                .ExecuteSqlAsync($"UPDATE files.FileObjects SET IsDeleted = 1 WHERE Id = {deleted.Id}", Ct);
        }

        var available = await SeedAsync(owner);
        var missing = Guid.NewGuid();

        foreach (var (fileId, requester) in new[]
        {
            (scanning.Id, owner),
            (quarantined.Id, owner),
            (deleted.Id, owner),
            (available.Id, stranger),
            (missing, owner),
        })
        {
            var result = await GetUsableAsync(fileId, requester);

            // One answer for every reason: no one can tell a foreign, an unfinished or a removed file from one that never existed.
            result.IsFailure.ShouldBeTrue();
            result.Error.Code.ShouldBe("files.not_found");
            result.Error.Parameters!["id"].ShouldBe(fileId);
        }

        (await GetUsableAsync(available.Id, owner)).IsSuccess.ShouldBeTrue();
    }

    private static string Checksum(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static async Task ShouldBeProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.ShouldBe(status);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("code").GetString().ShouldBe(code);
    }

    private async Task<Result<FileDescriptor>> GetUsableAsync(Guid fileId, Guid requestingUserId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IFileDirectory>().GetUsableAsync(fileId, requestingUserId, Ct);
    }

    /// <summary>Saves an <paramref name="ownerUserId"/>'s file in <paramref name="status"/> with its blob in the factory's storage root.</summary>
    private async Task<FileObject> SeedAsync(
        Guid ownerUserId,
        FileStatus status = FileStatus.Available,
        string fileName = "photo.png",
        string contentType = "image/png",
        FileKind kind = FileKind.Image)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IFileStorage>();
        var now = Factory.Time.GetUtcNow();
        var file = FileObject.Create(ownerUserId, FileStorageKeys.NewFinal(now), fileName, contentType, contentType, kind, Bytes.Length, Checksum(Bytes), now).Value;
        await storage.WriteAsync(file.StorageKey, new MemoryStream(Bytes), Ct);
        if (status == FileStatus.Available)
        {
            file.MarkAvailable(Bytes.Length, Checksum(Bytes), 4, 3, null).IsSuccess.ShouldBeTrue();
        }
        else if (status == FileStatus.Quarantined)
        {
            file.Quarantine().IsSuccess.ShouldBeTrue();
        }

        scope.ServiceProvider.GetRequiredService<IFileObjectRepository>().Add(file);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(Ct);
        return file;
    }

    private async Task<FileObject> FindIncludingDeletedAsync(Guid id)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var file = await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Set<FileObject>().IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(file => file.Id == id, Ct);
        return file.ShouldNotBeNull();
    }

    private async Task<OutboxMessage> OutboxMessageAsync<TDomainEvent>()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Set<OutboxMessage>().AsNoTracking()
            .SingleAsync(message => message.Type == typeof(TDomainEvent).FullName, Ct);
    }

    /// <summary>Runs the Files outbox dispatcher until it finds nothing due.</summary>
    private async Task DispatchFilesOutboxAsync()
    {
        const int MaxRounds = 100;
        var dispatcher = Factory.Services.GetRequiredService<OutboxDispatcher<FilesDbContext>>();
        for (var round = 0; round < MaxRounds; round++)
        {
            if (await dispatcher.ProcessBatchAsync(Ct) == 0)
            {
                return;
            }
        }

        throw new InvalidOperationException($"The Files outbox was still being dispatched after {MaxRounds} rounds.");
    }
}
