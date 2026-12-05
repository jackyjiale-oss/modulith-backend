using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TemplateName.Infrastructure.Common.Outbox;
using TemplateName.Infrastructure.Common.Persistence;
using TemplateName.IntegrationTests.Infrastructure;
using TemplateName.Modules.Audit.Domain.Trails;
using TemplateName.Modules.Audit.Infrastructure.Persistence;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Infrastructure.Persistence;
using TemplateName.SharedKernel.Auditing;

namespace TemplateName.IntegrationTests.Files;

/// <summary>The <c>files</c> schema as the host migrates it: the file object's round trip, its unique storage key, its soft delete and its audit trail.</summary>
public sealed class FilesPersistenceTests(IntegrationTestWebAppFactory factory) : IntegrationTestBase(factory)
{
    private static readonly Guid Owner = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    [Fact]
    public async Task Round_trips_a_file_object()
    {
        Factory.CurrentUser.UserId = Owner;
        var file = NewFile("blobs/one");
        await SaveAsync(repository => repository.Add(file));

        Factory.Time.Advance(TimeSpan.FromMinutes(1));
        await SaveAsync(
            async repository =>
            {
                var loaded = await repository.GetByIdAsync(file.Id, Ct);
                loaded.ShouldNotBeNull();
                loaded.MarkAvailable(1234, "ff00", 640, 480, "thumbs/one").IsSuccess.ShouldBeTrue();
            });

        await using var scope = Factory.Services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IFileObjectRepository>().GetByIdAsync(file.Id, Ct);

        stored.ShouldNotBeNull();
        stored.OwnerUserId.ShouldBe(Owner);
        stored.StorageKey.ShouldBe("blobs/one");
        stored.OriginalFileName.ShouldBe("photo.png");
        stored.DeclaredContentType.ShouldBe("image/png");
        stored.DetectedContentType.ShouldBe("image/png");
        stored.Kind.ShouldBe(FileKind.Image);
        stored.SizeBytes.ShouldBe(1234);
        stored.ChecksumSha256.ShouldBe("ff00");
        stored.ThumbnailStorageKey.ShouldBe("thumbs/one");
        stored.Width.ShouldBe(640);
        stored.Height.ShouldBe(480);
        stored.Status.ShouldBe(FileStatus.Available);
        stored.CreatedBy.ShouldBe(Owner);
        stored.UpdatedAt.ShouldBe(Factory.Time.GetUtcNow().UtcDateTime);
        stored.IsDeleted.ShouldBeFalse();

        // The persisted values of the byte-backed enums are the explicit ones, never the names.
        var context = scope.ServiceProvider.GetRequiredService<FilesDbContext>();
        var columns = await context.Database
            .SqlQuery<byte>($"SELECT CAST(Kind AS tinyint) AS Value FROM files.FileObjects WHERE Id = {file.Id}")
            .ToListAsync(Ct);
        columns.ShouldBe([(byte)FileKind.Image]);
        var statuses = await context.Database
            .SqlQuery<byte>($"SELECT CAST(Status AS tinyint) AS Value FROM files.FileObjects WHERE Id = {file.Id}")
            .ToListAsync(Ct);
        statuses.ShouldBe([(byte)FileStatus.Available]);
    }

    [Fact]
    public async Task Storage_key_is_unique()
    {
        await SaveAsync(repository => repository.Add(NewFile("blobs/same")));

        var exception = await Should.ThrowAsync<DbUpdateException>(() => SaveAsync(repository => repository.Add(NewFile("blobs/same"))));

        exception.InnerException!.Message.ShouldContain("IX_FileObjects_StorageKey");
    }

    [Fact]
    public async Task Thumbnail_storage_key_is_unique_but_many_files_may_have_none()
    {
        // Many rows without a thumbnail: the unique index is filtered to the rows that have one.
        await SaveAsync(repository =>
        {
            repository.Add(NewFile("blobs/no-thumb-1"));
            repository.Add(NewFile("blobs/no-thumb-2"));
            repository.Add(NewFile("blobs/no-thumb-3"));
        });

        var first = NewFile("blobs/thumb-1");
        first.MarkAvailable(10, "00", 4, 3, "thumbs/same").IsSuccess.ShouldBeTrue();
        await SaveAsync(repository => repository.Add(first));
        var second = NewFile("blobs/thumb-2");
        second.MarkAvailable(10, "00", 4, 3, "thumbs/same").IsSuccess.ShouldBeTrue();

        var exception = await Should.ThrowAsync<DbUpdateException>(() => SaveAsync(repository => repository.Add(second)));

        exception.InnerException!.Message.ShouldContain("IX_FileObjects_ThumbnailStorageKey");
    }

    [Fact]
    public async Task Remove_soft_deletes_and_hides_the_row()
    {
        Factory.CurrentUser.UserId = Owner;
        var file = NewFile("blobs/gone");
        await SaveAsync(repository => repository.Add(file));

        Factory.Time.Advance(TimeSpan.FromMinutes(1));
        await SaveAsync(
            async repository =>
            {
                var loaded = await repository.GetByIdAsync(file.Id, Ct);
                loaded.ShouldNotBeNull();
                repository.Remove(loaded);
            });

        await using var scope = Factory.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IFileObjectRepository>().GetByIdAsync(file.Id, Ct)).ShouldBeNull();

        var context = scope.ServiceProvider.GetRequiredService<FilesDbContext>();
        var deleted = await context.Set<FileObject>()
            .IgnoreQueryFilters([ModelConventions.SoftDeleteFilterName])
            .SingleAsync(candidate => candidate.Id == file.Id, Ct);
        deleted.IsDeleted.ShouldBeTrue();
        deleted.DeletedAt.ShouldBe(Factory.Time.GetUtcNow().UtcDateTime);
        deleted.DeletedBy.ShouldBe(Owner);
    }

    [Fact]
    public async Task Saving_a_file_writes_an_audit_change_set()
    {
        Factory.CurrentUser.UserId = Owner;
        var file = NewFile("blobs/audited");
        await SaveAsync(repository => repository.Add(file));

        await DispatchAsync();

        await using var scope = Factory.Services.CreateAsyncScope();
        var trails = await scope.ServiceProvider.GetRequiredService<AuditDbContext>().Set<AuditTrail>().AsNoTracking()
            .Where(trail => trail.EntityType == nameof(FileObject) && trail.EntityId == file.Id.ToString())
            .ToListAsync(Ct);

        var created = trails.ShouldHaveSingleItem();
        created.Module.ShouldBe("files");
        created.Action.ShouldBe(EntityChangeAction.Created);
        created.UserId.ShouldBe(Owner);
        var changes = JsonDocument.Parse(created.Changes).RootElement;
        changes.GetProperty("OriginalFileName").GetProperty("new").GetString().ShouldBe("photo.png");
        changes.GetProperty("Kind").GetProperty("new").GetString().ShouldBe("Image");
        changes.GetProperty("Status").GetProperty("new").GetString().ShouldBe("Scanning");

        // The blob names are marked [AuditIgnore] and never reach the trail.
        var keys = changes.EnumerateObject().Select(property => property.Name).ToList();
        keys.ShouldNotContain("StorageKey");
        keys.ShouldNotContain("ThumbnailStorageKey");
    }

    [Fact]
    public async Task Total_size_by_owner_sums_only_their_files_that_are_not_deleted()
    {
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        Factory.CurrentUser.UserId = owner;
        var gone = NewFile($"blobs/{Guid.NewGuid()}", owner, sizeBytes: 1_000);
        await SaveAsync(
            repository =>
            {
                repository.Add(NewFile($"blobs/{Guid.NewGuid()}", owner, sizeBytes: 300));
                repository.Add(NewFile($"blobs/{Guid.NewGuid()}", owner, sizeBytes: 45));
                repository.Add(NewFile($"blobs/{Guid.NewGuid()}", other, sizeBytes: 7_000));
                repository.Add(gone);
            });
        await SaveAsync(
            async repository =>
            {
                var loaded = await repository.GetByIdAsync(gone.Id, Ct);
                repository.Remove(loaded!);
            });

        await using var scope = Factory.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IFileObjectRepository>();

        (await repository.GetTotalSizeByOwnerAsync(owner, Ct)).ShouldBe(345);
        (await repository.GetTotalSizeByOwnerAsync(other, Ct)).ShouldBe(7_000);
        (await repository.GetTotalSizeByOwnerAsync(Guid.NewGuid(), Ct)).ShouldBe(0);
    }

    private FileObject NewFile(string storageKey) => NewFile(storageKey, Owner, sizeBytes: 10);

    private FileObject NewFile(string storageKey, Guid owner, long sizeBytes)
        => FileObject.Create(
            owner,
            storageKey,
            "photo.png",
            "image/png",
            "image/png",
            FileKind.Image,
            sizeBytes,
            checksumSha256: "00",
            Factory.Time.GetUtcNow()).Value;

    /// <summary>Runs <paramref name="change"/> through the repository in a scope of its own and saves it.</summary>
    private Task SaveAsync(Action<IFileObjectRepository> change)
        => SaveAsync(repository =>
        {
            change(repository);
            return Task.CompletedTask;
        });

    private async Task SaveAsync(Func<IFileObjectRepository, Task> change)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await change(scope.ServiceProvider.GetRequiredService<IFileObjectRepository>());
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(Ct);
    }

    /// <summary>Runs the Files outbox dispatcher until it finds nothing due, so the change set reaches the Audit module.</summary>
    private async Task DispatchAsync()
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
