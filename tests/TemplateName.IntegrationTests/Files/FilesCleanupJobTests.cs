using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TemplateName.Infrastructure.Common.Jobs;
using TemplateName.Infrastructure.Common.Persistence;
using TemplateName.IntegrationTests.Infrastructure;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Infrastructure.Persistence;
using TemplateName.Modules.Files.Infrastructure.Retention;
using TemplateName.Modules.Files.Infrastructure.Storage;

namespace TemplateName.IntegrationTests.Files;

/// <summary>
/// The Files cleanup job (ADR 0028): deleted and quarantined files past their retention lose their blobs and then their rows, abandoned
/// temporary blobs and partial writes older than a day go, and a final blob that no row owns (as its file or its thumbnail, deleted or
/// not) goes once it is a day old and in the current or one of the two previous months. Each test gives the job a storage root of its
/// own, so blobs left by other tests never count.
/// </summary>
public sealed class FilesCleanupJobTests(IntegrationTestWebAppFactory factory) : IntegrationTestBase(factory), IDisposable
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);
    private static readonly TimeSpan OneDay = TimeSpan.FromDays(1);
    private static readonly TimeSpan ThirtyDays = TimeSpan.FromDays(30);
    private static readonly byte[] Bytes = [1, 2, 3, 4];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "TemplateName.Files.CleanupTests", Guid.NewGuid().ToString("N"));
    private readonly Guid _owner = Guid.NewGuid();

    private DateTimeOffset Now => Factory.Time.GetUtcNow();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task The_job_is_registered_daily_under_its_name_and_the_scheduler_runs_it()
    {
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var job = scope.ServiceProvider.GetServices<RecurringJobRegistration>()
                .Select(registration => (IRecurringJob)scope.ServiceProvider.GetRequiredService(registration.JobType))
                .Single(candidate => candidate.Name == "FilesCleanup");

            job.ShouldBeOfType<FilesCleanupJob>();
            job.DefaultInterval.ShouldBe(OneDay);
            FilesCleanupJob.JobName.ShouldBe("FilesCleanup");
        }

        // The host's own configuration: a 30-day retention for deleted files, and the factory's storage root.
        var file = await SeedAsync(Factory.Services.GetRequiredService<IFileStorage>());
        await MarkDeletedAsync(file.Id, Now - ThirtyDays - OneSecond);
        var runner = Factory.Services.GetRequiredService<RecurringJobRunner>();

        (await runner.RunDueAsync(name => name == FilesCleanupJob.JobName, Ct)).ShouldBe(1);

        (await RowExistsAsync(file.Id)).ShouldBeFalse();
        File.Exists(Path.Combine(Factory.FilesRootPath, file.StorageKey)).ShouldBeFalse();
    }

    [Fact]
    public async Task The_storage_root_has_a_ready_health_check()
    {
        var registration = Factory.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
            .Single(candidate => candidate.Name == "files-storage");

        registration.Tags.ShouldContain("ready");
        registration.FailureStatus.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task A_deleted_file_past_retention_loses_its_blob_and_thumbnail_then_its_row_and_one_inside_retention_stays()
    {
        var storage = Storage();
        var expired = await SeedAsync(storage, thumbnail: true);
        var exactly = await SeedAsync(storage, thumbnail: true);
        var recent = await SeedAsync(storage);
        var live = await SeedAsync(storage);
        await MarkDeletedAsync(expired.Id, Now - ThirtyDays - OneSecond);
        await MarkDeletedAsync(exactly.Id, Now - ThirtyDays);
        await MarkDeletedAsync(recent.Id, Now - OneDay);
        await AgeAsync(live.Id, createdAt: Now - TimeSpan.FromDays(400), updatedAt: Now - TimeSpan.FromDays(400));

        await RunAsync(storage);

        (await RowExistsAsync(expired.Id)).ShouldBeFalse();
        BlobExists(expired.StorageKey).ShouldBeFalse();
        BlobExists(expired.ThumbnailStorageKey!).ShouldBeFalse();
        foreach (var kept in new[] { exactly, recent, live })
        {
            (await RowExistsAsync(kept.Id)).ShouldBeTrue();
            BlobExists(kept.StorageKey).ShouldBeTrue();
        }

        BlobExists(exactly.ThumbnailStorageKey!).ShouldBeTrue();
    }

    [Fact]
    public async Task A_quarantined_file_past_retention_goes_and_one_inside_retention_stays()
    {
        var storage = Storage();
        var expired = await SeedAsync(storage, FileStatus.Quarantined);
        var neverUpdated = await SeedAsync(storage, FileStatus.Quarantined);
        var recentlyQuarantined = await SeedAsync(storage, FileStatus.Quarantined);
        var exactly = await SeedAsync(storage, FileStatus.Quarantined);
        var oldAvailable = await SeedAsync(storage);
        await AgeAsync(expired.Id, createdAt: Now - TimeSpan.FromDays(60), updatedAt: Now - ThirtyDays - OneSecond);

        // Quarantined without an UpdatedAt stamp: the age falls back to CreatedAt.
        await AgeAsync(neverUpdated.Id, createdAt: Now - ThirtyDays - OneSecond, updatedAt: null);

        // Uploaded long ago but quarantined yesterday: the quarantine's own time counts, not the upload's.
        await AgeAsync(recentlyQuarantined.Id, createdAt: Now - TimeSpan.FromDays(60), updatedAt: Now - OneDay);
        await AgeAsync(exactly.Id, createdAt: Now - TimeSpan.FromDays(60), updatedAt: Now - ThirtyDays);
        await AgeAsync(oldAvailable.Id, createdAt: Now - TimeSpan.FromDays(60), updatedAt: Now - TimeSpan.FromDays(60));

        await RunAsync(storage);

        foreach (var gone in new[] { expired, neverUpdated })
        {
            (await RowExistsAsync(gone.Id)).ShouldBeFalse();
            BlobExists(gone.StorageKey).ShouldBeFalse();
        }

        foreach (var kept in new[] { recentlyQuarantined, exactly, oldAvailable })
        {
            (await RowExistsAsync(kept.Id)).ShouldBeTrue();
            BlobExists(kept.StorageKey).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task A_retention_of_zero_leaves_deleted_and_quarantined_files_alone_but_the_blob_sweeps_still_run()
    {
        var storage = Storage();
        var deleted = await SeedAsync(storage, thumbnail: true);
        var quarantined = await SeedAsync(storage, FileStatus.Quarantined);
        await MarkDeletedAsync(deleted.Id, Now - TimeSpan.FromDays(4000));
        await AgeAsync(quarantined.Id, createdAt: Now - TimeSpan.FromDays(4000), updatedAt: Now - TimeSpan.FromDays(4000));
        var temporary = await WriteBlobAsync(storage, FileStorageKeys.NewTemporary(), OneDay + OneSecond);
        var orphan = await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now), OneDay + OneSecond);

        await RunAsync(storage, deleted: TimeSpan.Zero, quarantined: TimeSpan.Zero);

        (await RowExistsAsync(deleted.Id)).ShouldBeTrue();
        (await RowExistsAsync(quarantined.Id)).ShouldBeTrue();
        BlobExists(deleted.StorageKey).ShouldBeTrue();
        BlobExists(deleted.ThumbnailStorageKey!).ShouldBeTrue();
        BlobExists(quarantined.StorageKey).ShouldBeTrue();
        BlobExists(temporary).ShouldBeFalse();
        BlobExists(orphan).ShouldBeFalse();
    }

    [Fact]
    public async Task A_temporary_blob_older_than_a_day_goes_and_a_fresh_one_stays()
    {
        var storage = Storage();
        var old = await WriteBlobAsync(storage, FileStorageKeys.NewTemporary(), OneDay + OneSecond);
        var fresh = await WriteBlobAsync(storage, FileStorageKeys.NewTemporary(), OneDay - OneHour);

        var result = await RunAsync(storage);

        result.Processed.ShouldBe(1);
        BlobExists(old).ShouldBeFalse();
        BlobExists(fresh).ShouldBeTrue();
    }

    [Fact]
    public async Task A_partial_write_older_than_a_day_goes_and_a_fresh_one_stays()
    {
        var storage = Storage();
        var partials = Path.Combine(_root, ".partial");
        Directory.CreateDirectory(partials);
        var old = Path.Combine(partials, Guid.NewGuid().ToString("N"));
        var fresh = Path.Combine(partials, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(old, Bytes, Ct);
        await File.WriteAllBytesAsync(fresh, Bytes, Ct);
        File.SetLastWriteTimeUtc(old, (Now - OneDay - OneSecond).UtcDateTime);
        File.SetLastWriteTimeUtc(fresh, (Now - OneHour).UtcDateTime);

        var result = await RunAsync(storage);

        result.Processed.ShouldBe(1);
        File.Exists(old).ShouldBeFalse();
        File.Exists(fresh).ShouldBeTrue();
    }

    [Fact]
    public async Task An_old_final_blob_that_no_row_owns_goes_and_every_owned_or_young_or_out_of_window_blob_stays()
    {
        var storage = Storage();
        var old = OneDay + OneSecond;

        // Owned: as a row's file, only as a row's thumbnail, and by a soft-deleted row still inside its retention.
        var owner = await SeedAsync(storage, thumbnail: true);
        var deletedOwner = await SeedAsync(storage, thumbnail: true);
        await MarkDeletedAsync(deletedOwner.Id, Now - OneDay);
        foreach (var key in new[] { owner.StorageKey, owner.ThumbnailStorageKey!, deletedOwner.StorageKey, deletedOwner.ThumbnailStorageKey! })
        {
            Age(key, TimeSpan.FromDays(10));
        }

        var orphanThisMonth = await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now), old);
        var orphanLastMonth = await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now.AddMonths(-1)), TimeSpan.FromDays(20));
        var orphanTwoMonthsAgo = await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now.AddMonths(-2)), TimeSpan.FromDays(50));
        var youngOrphan = await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now), OneDay - OneHour);
        var orphanOutsideWindow = await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now.AddMonths(-3)), TimeSpan.FromDays(80));

        await RunAsync(storage);

        BlobExists(orphanThisMonth).ShouldBeFalse();
        BlobExists(orphanLastMonth).ShouldBeFalse();
        BlobExists(orphanTwoMonthsAgo).ShouldBeFalse();
        foreach (var key in new[] { owner.StorageKey, owner.ThumbnailStorageKey!, deletedOwner.StorageKey, deletedOwner.ThumbnailStorageKey! })
        {
            BlobExists(key).ShouldBeTrue($"{key} is owned by a row");
        }

        BlobExists(youngOrphan).ShouldBeTrue("a blob younger than a day may belong to an upload still in flight");
        BlobExists(orphanOutsideWindow).ShouldBeTrue("orphans older than the window are not reclaimed");
        (await RowExistsAsync(owner.Id)).ShouldBeTrue();
        (await RowExistsAsync(deletedOwner.Id)).ShouldBeTrue();
    }

    [Fact]
    public async Task A_blob_owned_only_by_a_quarantined_row_inside_retention_stays()
    {
        var storage = Storage();
        var quarantined = await SeedAsync(storage, FileStatus.Quarantined);
        Age(quarantined.StorageKey, TimeSpan.FromDays(5));

        await RunAsync(storage);

        BlobExists(quarantined.StorageKey).ShouldBeTrue();
    }

    [Fact]
    public async Task A_failing_blob_delete_keeps_the_row_for_the_next_run_and_the_job_goes_on_with_the_next_row()
    {
        var real = Storage();
        var stuck = await SeedAsync(real);
        var stuckThumbnail = await SeedAsync(real, thumbnail: true);
        var next = await SeedAsync(real);
        foreach (var file in new[] { stuck, stuckThumbnail, next })
        {
            await MarkDeletedAsync(file.Id, Now - ThirtyDays - OneDay);
        }

        var failing = new FailingDeleteStorage(real, [stuck.StorageKey, stuckThumbnail.ThumbnailStorageKey!]);

        await RunAsync(failing);

        (await RowExistsAsync(stuck.Id)).ShouldBeTrue();
        BlobExists(stuck.StorageKey).ShouldBeTrue();
        (await RowExistsAsync(stuckThumbnail.Id)).ShouldBeTrue("its thumbnail could not be deleted");
        BlobExists(stuckThumbnail.ThumbnailStorageKey!).ShouldBeTrue();
        (await RowExistsAsync(next.Id)).ShouldBeFalse();
        BlobExists(next.StorageKey).ShouldBeFalse();

        // Once the storage recovers, the next run finishes the job; the blob already gone is no error.
        await RunAsync(real);

        (await RowExistsAsync(stuck.Id)).ShouldBeFalse();
        (await RowExistsAsync(stuckThumbnail.Id)).ShouldBeFalse();
        BlobExists(stuck.StorageKey).ShouldBeFalse();
        BlobExists(stuckThumbnail.StorageKey).ShouldBeFalse();
        BlobExists(stuckThumbnail.ThumbnailStorageKey!).ShouldBeFalse();
    }

    [Fact]
    public async Task More_deleted_rows_than_one_batch_are_all_processed_across_batches()
    {
        var storage = Storage();
        var files = new List<FileObject>();
        for (var index = 0; index < 5; index++)
        {
            var file = await SeedAsync(storage);
            await MarkDeletedAsync(file.Id, Now - ThirtyDays - OneDay);
            files.Add(file);
        }

        await RunAsync(storage, batchSize: 2, maxBatchesPerRun: 10);

        foreach (var file in files)
        {
            (await RowExistsAsync(file.Id)).ShouldBeFalse();
            BlobExists(file.StorageKey).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task A_backlog_larger_than_one_run_drains_over_several_runs()
    {
        var storage = Storage();
        var ids = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            var file = await SeedAsync(storage);
            await MarkDeletedAsync(file.Id, Now - ThirtyDays - OneDay);
            ids.Add(file.Id);
        }

        await RunAsync(storage, batchSize: 2, maxBatchesPerRun: 1);
        (await CountRowsAsync()).ShouldBe(3);
        await RunAsync(storage, batchSize: 2, maxBatchesPerRun: 1);
        (await CountRowsAsync()).ShouldBe(1);
        await RunAsync(storage, batchSize: 2, maxBatchesPerRun: 1);
        (await CountRowsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Orphans_are_looked_up_a_batch_at_a_time_and_owned_blobs_never_starve_the_sweep()
    {
        var storage = Storage();
        var owned = await SeedAsync(storage, thumbnail: true);
        Age(owned.StorageKey, TimeSpan.FromDays(5));
        Age(owned.ThumbnailStorageKey!, TimeSpan.FromDays(5));
        var orphans = new List<string>();
        for (var index = 0; index < 7; index++)
        {
            orphans.Add(await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now), TimeSpan.FromDays(2)));
        }

        // Two keys per lookup, and a per-run cap of eight orphan deletions (2 x 4): the sweep still reads the whole window, so the owned
        // blobs listed first cannot keep the orphans after them from ever being reached.
        var result = await RunAsync(storage, batchSize: 2, maxBatchesPerRun: 4);

        result.Processed.ShouldBe(7);
        orphans.ShouldAllBe(key => !BlobExists(key));
        BlobExists(owned.StorageKey).ShouldBeTrue();
        BlobExists(owned.ThumbnailStorageKey!).ShouldBeTrue();
    }

    [Fact]
    public async Task An_empty_table_skips_the_orphan_sweep_with_one_warning_and_every_blob_stays()
    {
        // A root paired with an empty database (a failover to a freshly migrated one, a mistyped connection string): every blob would
        // look unowned.
        var storage = Storage();
        var blobs = new List<string>
        {
            await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now), TimeSpan.FromDays(2)),
            await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now.AddMonths(-1)), TimeSpan.FromDays(20)),
            await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now.AddMonths(-2)), TimeSpan.FromDays(50)),
        };
        var logger = new CapturingLogger();

        var result = await RunAsync(storage, logger: logger);

        result.Processed.ShouldBe(0);
        blobs.ShouldAllBe(key => BlobExists(key));
        var warning = logger.Entries.ShouldHaveSingleItem();
        warning.Level.ShouldBe(LogLevel.Warning);
        warning.Message.ShouldContain("no rows");
        warning.Message.ShouldContain("exactly one database");
    }

    [Fact]
    public async Task A_mass_orphan_signature_stops_the_sweep_before_its_first_delete_with_one_warning()
    {
        // 250 old blobs of which 10 are owned: a root paired with the wrong database. The first full lookup already trips the brake.
        var storage = Storage();
        var owned = await SeedManyAsync(storage, 10, TimeSpan.FromDays(2));
        var orphans = await WriteOrphansAsync(storage, 240);
        var logger = new CapturingLogger();

        var result = await RunAsync(storage, logger: logger);

        result.Processed.ShouldBe(0);
        orphans.ShouldAllBe(key => BlobExists(key));
        owned.ShouldAllBe(file => BlobExists(file.StorageKey));
        var warning = logger.Entries.ShouldHaveSingleItem();
        warning.Level.ShouldBe(LogLevel.Warning);
        warning.Message.ShouldContain("exactly one database");
        warning.Message.ShouldContain(" of 200 ");
        warning.Message.ShouldNotContain(_root);
    }

    [Fact]
    public async Task Fewer_than_two_hundred_examined_keys_all_unowned_are_deleted()
    {
        // The table has a row (its blob is too young to be examined), and a small set of genuine orphans still cleans up.
        var storage = Storage();
        var row = await SeedAsync(storage);
        var orphans = await WriteOrphansAsync(storage, 150);
        var logger = new CapturingLogger();

        var result = await RunAsync(storage, logger: logger);

        result.Processed.ShouldBe(150);
        orphans.ShouldAllBe(key => !BlobExists(key));
        BlobExists(row.StorageKey).ShouldBeTrue();
        logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_healthy_store_with_a_few_orphans_loses_only_the_orphans()
    {
        var storage = Storage();
        var owned = await SeedManyAsync(storage, 210, TimeSpan.FromDays(2));
        var orphans = await WriteOrphansAsync(storage, 5);
        var logger = new CapturingLogger();

        var result = await RunAsync(storage, logger: logger);

        result.Processed.ShouldBe(5);
        orphans.ShouldAllBe(key => !BlobExists(key));
        owned.ShouldAllBe(file => BlobExists(file.StorageKey));
        logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Orphan_deletions_are_capped_per_run_and_a_backlog_drains_over_later_runs()
    {
        var storage = Storage();
        await SeedAsync(storage);
        var orphans = await WriteOrphansAsync(storage, 7);

        // Batch size 2 and two batches a run: at most four orphan deletions a run.
        (await RunAsync(storage, batchSize: 2, maxBatchesPerRun: 2)).Processed.ShouldBe(4);
        orphans.Count(BlobExists).ShouldBe(3);
        (await RunAsync(storage, batchSize: 2, maxBatchesPerRun: 2)).Processed.ShouldBe(3);
        orphans.Count(BlobExists).ShouldBe(0);
    }

    private LocalFileStorage Storage()
    {
        Directory.CreateDirectory(_root);
        return new LocalFileStorage(
            Options.Create(new FilesOptions { Local = new LocalStorageOptions { RootPath = _root } }),
            Factory.Services.GetRequiredService<IHostEnvironment>());
    }

    private async Task<JobResult> RunAsync(
        IFileStorage storage,
        TimeSpan? deleted = null,
        TimeSpan? quarantined = null,
        int batchSize = 1000,
        int maxBatchesPerRun = 100,
        ILogger<FilesCleanupJob>? logger = null)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var files = new FilesOptions
        {
            Retention = new FilesRetentionOptions { Deleted = deleted ?? ThirtyDays, Quarantined = quarantined ?? ThirtyDays },
        };
        var job = new FilesCleanupJob(
            scope.ServiceProvider.GetRequiredService<FilesDbContext>(),
            storage,
            Factory.Time,
            Options.Create(new JobsOptions { MaxBatchesPerRun = maxBatchesPerRun }),
            Options.Create(new RetentionOptions { BatchSize = batchSize }),
            Options.Create(files),
            logger ?? scope.ServiceProvider.GetRequiredService<ILogger<FilesCleanupJob>>());

        return await job.RunAsync(Ct);
    }

    /// <summary>Saves an available (or <paramref name="status"/>) file of <see cref="_owner"/> with its blob, and a thumbnail blob when asked.</summary>
    private async Task<FileObject> SeedAsync(IFileStorage storage, FileStatus status = FileStatus.Available, bool thumbnail = false)
    {
        var now = Now;
        var file = FileObject.Create(_owner, FileStorageKeys.NewFinal(now), "photo.png", "image/png", "image/png", FileKind.Image, Bytes.Length, "00", now).Value;
        await storage.WriteAsync(file.StorageKey, new MemoryStream(Bytes), Ct);
        string? thumbnailKey = null;
        if (thumbnail)
        {
            thumbnailKey = FileStorageKeys.NewFinal(now);
            await storage.WriteAsync(thumbnailKey, new MemoryStream(Bytes), Ct);
        }

        if (status == FileStatus.Available)
        {
            file.MarkAvailable(Bytes.Length, "00", 4, 3, thumbnailKey).IsSuccess.ShouldBeTrue();
        }
        else if (status == FileStatus.Quarantined)
        {
            file.Quarantine().IsSuccess.ShouldBeTrue();
        }

        await using var scope = Factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FilesDbContext>();
        context.Add(file);
        await context.SaveChangesAsync(Ct);
        return file;
    }

    /// <summary>Saves <paramref name="count"/> available files in one save, their blobs aged by <paramref name="age"/>.</summary>
    private async Task<List<FileObject>> SeedManyAsync(IFileStorage storage, int count, TimeSpan age)
    {
        var now = Now;
        var files = new List<FileObject>(count);
        for (var index = 0; index < count; index++)
        {
            var file = FileObject.Create(_owner, FileStorageKeys.NewFinal(now), "photo.png", "image/png", "image/png", FileKind.Image, Bytes.Length, "00", now).Value;
            file.MarkAvailable(Bytes.Length, "00", 4, 3, null).IsSuccess.ShouldBeTrue();
            await WriteBlobAsync(storage, file.StorageKey, age);
            files.Add(file);
        }

        await using var scope = Factory.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<FilesDbContext>();
        context.AddRange(files);
        await context.SaveChangesAsync(Ct);
        return files;
    }

    /// <summary>Writes <paramref name="count"/> final blobs of this month, two days old, that no row names.</summary>
    private async Task<List<string>> WriteOrphansAsync(IFileStorage storage, int count)
    {
        var keys = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            keys.Add(await WriteBlobAsync(storage, FileStorageKeys.NewFinal(Now), TimeSpan.FromDays(2)));
        }

        return keys;
    }

    private async Task MarkDeletedAsync(Guid id, DateTimeOffset deletedAt)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Database.ExecuteSqlAsync(
            $"UPDATE files.FileObjects SET IsDeleted = 1, DeletedAt = {deletedAt.UtcDateTime} WHERE Id = {id}",
            Ct);
    }

    private async Task AgeAsync(Guid id, DateTimeOffset createdAt, DateTimeOffset? updatedAt)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Database.ExecuteSqlAsync(
            $"UPDATE files.FileObjects SET CreatedAt = {createdAt.UtcDateTime}, UpdatedAt = {updatedAt?.UtcDateTime} WHERE Id = {id}",
            Ct);
    }

    private async Task<string> WriteBlobAsync(IFileStorage storage, string key, TimeSpan age)
    {
        await storage.WriteAsync(key, new MemoryStream(Bytes), Ct);
        Age(key, age);
        return key;
    }

    private void Age(string key, TimeSpan age) => File.SetLastWriteTimeUtc(Path.Combine(_root, key), (Now - age).UtcDateTime);

    private bool BlobExists(string key) => File.Exists(Path.Combine(_root, key));

    private async Task<bool> RowExistsAsync(Guid id)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Set<FileObject>().IgnoreQueryFilters()
            .AnyAsync(file => file.Id == id, Ct);
    }

    private async Task<int> CountRowsAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Set<FileObject>().IgnoreQueryFilters().CountAsync(Ct);
    }

    /// <summary>Records what the job logs at warning level or above.</summary>
    private sealed class CapturingLogger : ILogger<FilesCleanupJob>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    /// <summary>The real storage, except that deleting one of <paramref name="failing"/> throws, as a locked or unreachable blob does.</summary>
    private sealed class FailingDeleteStorage(IFileStorage inner, HashSet<string> failing) : IFileStorage
    {
        public Task WriteAsync(string key, Stream content, CancellationToken cancellationToken) => inner.WriteAsync(key, content, cancellationToken);

        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken) => inner.OpenReadAsync(key, cancellationToken);

        public Task MoveAsync(string fromKey, string toKey, CancellationToken cancellationToken) => inner.MoveAsync(fromKey, toKey, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
            failing.Contains(key) ? throw new IOException("The blob is locked.") : inner.DeleteAsync(key, cancellationToken);

        public async IAsyncEnumerable<string> ListOlderThanAsync(
            string prefix, DateTimeOffset cutoff, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var key in inner.ListOlderThanAsync(prefix, cutoff, cancellationToken))
            {
                yield return key;
            }
        }

        public Task<int> PurgePartialsAsync(DateTimeOffset cutoff, CancellationToken cancellationToken) =>
            inner.PurgePartialsAsync(cutoff, cancellationToken);
    }
}
