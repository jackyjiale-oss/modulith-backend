using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TemplateName.Infrastructure.Common.Jobs;
using TemplateName.Infrastructure.Common.Persistence;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Infrastructure.Persistence;

namespace TemplateName.Modules.Files.Infrastructure.Retention;

/// <summary>
/// Reclaims the Files module's storage (ADR 0028), in this order: deleted files older than <c>Files:Retention:Deleted</c> (after
/// <c>DeletedAt</c>) and quarantined files older than <c>Files:Retention:Quarantined</c> (after <c>UpdatedAt</c>, the quarantine, else
/// <c>CreatedAt</c>) lose their blob and thumbnail and then their row; temporary blobs and partial writes older than
/// <see cref="AbandonedUploadAge"/> go; and so does a final blob of the current or the two previous months that is older than that and that
/// no row, deleted or not, names as its <c>StorageKey</c> or <c>ThumbnailStorageKey</c>, unless the sweep's brakes against a storage root
/// paired with the wrong database hold it back (see <see cref="DeleteOrphansAsync"/>). A retention of zero turns off only its own step.
/// The row steps read <c>Retention:BatchSize</c> rows a batch, at most <c>Jobs:MaxBatchesPerRun</c> batches a step, so a backlog drains
/// over several runs; a row whose blob cannot be deleted stays for the next run. Named <c>FilesCleanup</c>, daily.
/// </summary>
internal sealed partial class FilesCleanupJob(
    FilesDbContext context,
    IFileStorage storage,
    TimeProvider timeProvider,
    IOptions<JobsOptions> jobs,
    IOptions<RetentionOptions> retention,
    IOptions<FilesOptions> files,
    ILogger<FilesCleanupJob> logger) : IRecurringJob
{
    internal const string JobName = "FilesCleanup";

    // An upload moves its blob out of tmp/ and saves its row seconds after writing it, so a blob a day old belongs to no upload in flight.
    internal static readonly TimeSpan AbandonedUploadAge = TimeSpan.FromDays(1);

    /// <summary>The current month and the two before it: the folders the orphan sweep reads. Older orphans are not reclaimed.</summary>
    private const int OrphanWindowMonths = 3;

    /// <summary>The most keys one ownership lookup sends as parameters (twice: as file and as thumbnail), well under SQL Server's 2,100.</summary>
    private const int MaxOwnershipLookup = 200;

    /// <summary>
    /// The keys the orphan sweep examines before it deletes any: from then on, more than half of them unowned means the storage root
    /// belongs to another database (or a restore put them out of step), and the sweep stops for the run.
    /// </summary>
    private const int MassOrphanMinimum = 200;

    private const string Table = "[" + FilesDbContext.Schema + "].[FileObjects]";

    private const string DeletedCandidatesSql =
        "SELECT TOP (@Batch) [Id], [StorageKey], [ThumbnailStorageKey] FROM " + Table
        + " WHERE [IsDeleted] = 1 AND [DeletedAt] < @Cutoff AND [Id] > @After ORDER BY [Id];";

    private const string QuarantinedCandidatesSql =
        "SELECT TOP (@Batch) [Id], [StorageKey], [ThumbnailStorageKey] FROM " + Table
        + " WHERE [IsDeleted] = 0 AND [Status] = @Quarantined AND COALESCE([UpdatedAt], [CreatedAt]) < @Cutoff AND [Id] > @After ORDER BY [Id];";

    public string Name => JobName;

    public TimeSpan DefaultInterval => TimeSpan.FromDays(1);

    public async Task<JobResult> RunAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var settings = files.Value.Retention;
        var processed = 0;

        if (settings.Deleted > TimeSpan.Zero)
        {
            processed += await PurgeRowsAsync(RowState.Deleted, (now - settings.Deleted).UtcDateTime, cancellationToken);
        }

        if (settings.Quarantined > TimeSpan.Zero)
        {
            processed += await PurgeRowsAsync(RowState.Quarantined, (now - settings.Quarantined).UtcDateTime, cancellationToken);
        }

        var abandonedBefore = now - AbandonedUploadAge;
        processed += await DeleteTemporaryBlobsAsync(abandonedBefore, cancellationToken);
        processed += await storage.PurgePartialsAsync(abandonedBefore, cancellationToken);
        processed += await DeleteOrphansAsync(now, abandonedBefore, cancellationToken);

        return new JobResult(processed);
    }

    /// <summary>
    /// Deletes the blobs and then the rows of the files in <paramref name="state"/> older than <paramref name="cutoff"/>, a batch at a
    /// time in key order. A batch reads past the last key of the previous one, so a row kept because its blob could not be deleted never
    /// stops the step; the delete repeats the predicate, so a row that changed since it was read stays.
    /// </summary>
    private async Task<int> PurgeRowsAsync(RowState state, DateTime cutoff, CancellationToken cancellationToken)
    {
        var batchSize = retention.Value.BatchSize;
        var after = Guid.Empty;
        var deleted = 0;
        for (var batch = 0; batch < jobs.Value.MaxBatchesPerRun; batch++)
        {
            var candidates = await ReadCandidatesAsync(state, cutoff, after, batchSize, cancellationToken);
            if (candidates.Count == 0)
            {
                break;
            }

            after = candidates[^1].Id;
            var blobless = new List<Guid>(candidates.Count);
            foreach (var candidate in candidates)
            {
                if (await TryDeleteBlobsAsync(candidate, cancellationToken))
                {
                    blobless.Add(candidate.Id);
                }
            }

            if (blobless.Count > 0)
            {
                deleted += await DeleteRowsAsync(state, blobless, cutoff, cancellationToken);
            }

            if (candidates.Count < batchSize)
            {
                break;
            }
        }

        return deleted;
    }

    private Task<List<Candidate>> ReadCandidatesAsync(RowState state, DateTime cutoff, Guid after, int batchSize, CancellationToken cancellationToken)
    {
        List<SqlParameter> parameters =
        [
            new("@Batch", SqlDbType.Int) { Value = batchSize },
            new("@Cutoff", SqlDbType.DateTime2) { Scale = 3, Value = cutoff },
            new("@After", SqlDbType.UniqueIdentifier) { Value = after },
        ];
        if (state == RowState.Quarantined)
        {
            parameters.Add(new("@Quarantined", SqlDbType.TinyInt) { Value = (byte)FileStatus.Quarantined });
        }

        var sql = state == RowState.Deleted ? DeletedCandidatesSql : QuarantinedCandidatesSql;
        return context.Database.SqlQueryRaw<Candidate>(sql, [.. parameters]).ToListAsync(cancellationToken);
    }

    private Task<int> DeleteRowsAsync(RowState state, List<Guid> ids, DateTime cutoff, CancellationToken cancellationToken)
    {
        var rows = context.Set<FileObject>().IgnoreQueryFilters().Where(file => ids.Contains(file.Id));
        // No restore or re-scan path exists, so a quarantined (or deleted) row cannot change state between the candidate read and this
        // delete; the predicate is repeated anyway.
        rows = state == RowState.Deleted
            ? rows.Where(file => file.IsDeleted && file.DeletedAt < cutoff)
            : rows.Where(file => !file.IsDeleted && file.Status == FileStatus.Quarantined && (file.UpdatedAt ?? file.CreatedAt) < cutoff);
        return rows.ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Deletes the file's blob and its thumbnail; false (logged) when either fails, so the row stays for the next run.</summary>
    private async Task<bool> TryDeleteBlobsAsync(Candidate candidate, CancellationToken cancellationToken)
    {
        try
        {
            await DeleteBlobAsync(candidate.StorageKey, cancellationToken);
            if (candidate.ThumbnailStorageKey is { } thumbnail)
            {
                await DeleteBlobAsync(thumbnail, cancellationToken);
            }

            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogRowBlobDeleteFailed(logger, exception, candidate.Id);
            return false;
        }
    }

    /// <summary>Deletes a blob; one that is already gone is not an error.</summary>
    private async Task DeleteBlobAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await storage.DeleteAsync(key, cancellationToken);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Already gone: what the step wanted.
        }
    }

    /// <summary>Deletes the <c>tmp/</c> blobs older than <paramref name="cutoff"/>: at most a step's worth of batches per run.</summary>
    private async Task<int> DeleteTemporaryBlobsAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var batchSize = retention.Value.BatchSize;
        var limit = (long)batchSize * jobs.Value.MaxBatchesPerRun;
        var seen = 0L;
        var deleted = 0;
        var batch = new List<string>(batchSize);
        await foreach (var key in storage.ListOlderThanAsync(FileStorageKeys.TemporaryPrefix, cutoff, cancellationToken))
        {
            batch.Add(key);
            if (++seen >= limit)
            {
                break;
            }

            if (batch.Count == batchSize)
            {
                deleted += await DeleteBlobsAsync(batch, cancellationToken);
                batch.Clear();
            }
        }

        return deleted + await DeleteBlobsAsync(batch, cancellationToken);
    }

    /// <summary>
    /// Deletes the final blobs of the current and the two previous months (UTC) that are older than <paramref name="cutoff"/> and that no
    /// row owns. The window is read whole every run (the lookups are bounded, not the listing): a cap on the listing would let the same
    /// owned blobs, listed first every time, keep the orphans after them from ever being reached. Three brakes guard against a storage root
    /// paired with the wrong database, where every blob looks unowned: the step is skipped when the table has no rows at all; no blob is
    /// deleted until <see cref="MassOrphanMinimum"/> keys have been examined (or the window ends first), and the step stops for the run as
    /// soon as more than half of the keys examined so far are unowned, before the lookup that tips it is deleted; and at most
    /// <c>Retention:BatchSize</c> x <c>Jobs:MaxBatchesPerRun</c> blobs go per run.
    /// </summary>
    private async Task<int> DeleteOrphansAsync(DateTimeOffset now, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        if (!await context.Set<FileObject>().IgnoreQueryFilters().AnyAsync(cancellationToken))
        {
            LogOrphanSweepSkippedEmptyTable(logger);
            return 0;
        }

        var lookupSize = Math.Min(retention.Value.BatchSize, MaxOwnershipLookup);
        var sweep = new OrphanSweep((long)retention.Value.BatchSize * jobs.Value.MaxBatchesPerRun);
        var month = new DateTime(now.UtcDateTime.Year, now.UtcDateTime.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var offset = 0; offset < OrphanWindowMonths && !sweep.Stopped; offset++)
        {
            // The folder FileStorageKeys.NewFinal files a key of that month under (Gregorian, whatever the culture).
            var folder = month.AddMonths(-offset);
            var prefix = $"{folder.Year:D4}/{folder.Month:D2}";
            var batch = new List<string>(lookupSize);
            await foreach (var key in storage.ListOlderThanAsync(prefix, cutoff, cancellationToken))
            {
                batch.Add(key);
                if (batch.Count == lookupSize)
                {
                    await ExamineAsync(sweep, batch, prefix, cancellationToken);
                    batch.Clear();
                    if (sweep.Stopped)
                    {
                        break;
                    }
                }
            }

            if (!sweep.Stopped)
            {
                await ExamineAsync(sweep, batch, prefix, cancellationToken);
            }
        }

        // A window with fewer keys than the mass-orphan minimum: what was held back is a small genuine orphan set.
        if (!sweep.Stopped)
        {
            await DeletePendingAsync(sweep, cancellationToken);
        }

        return sweep.Deleted;
    }

    /// <summary>
    /// Looks up one batch of listed keys, counts them, and holds their unowned keys back; once enough keys have been examined, deletes what
    /// is held back unless the running share of unowned keys trips the mass-orphan brake, in which case nothing more is deleted this run.
    /// </summary>
    private async Task ExamineAsync(OrphanSweep sweep, List<string> keys, string prefix, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return;
        }

        var unowned = await FindUnownedAsync(keys, cancellationToken);
        sweep.Examined += keys.Count;
        sweep.Unowned += unowned.Count;
        sweep.Pending.AddRange(unowned);
        if (sweep.Examined < MassOrphanMinimum)
        {
            return;
        }

        if (sweep.Unowned * 2 > sweep.Examined)
        {
            sweep.Stopped = true;
            LogMassOrphanBrake(logger, sweep.Unowned, sweep.Examined, prefix);
            return;
        }

        await DeletePendingAsync(sweep, cancellationToken);
    }

    /// <summary>Deletes the held-back unowned keys, up to the per-run cap; reaching the cap stops the step (a later run drains the rest).</summary>
    private async Task DeletePendingAsync(OrphanSweep sweep, CancellationToken cancellationToken)
    {
        var room = (int)Math.Min(sweep.Pending.Count, sweep.Cap - sweep.Attempted);
        sweep.Attempted += room;
        sweep.Deleted += await DeleteBlobsAsync(sweep.Pending.GetRange(0, room), cancellationToken);
        sweep.Pending.Clear();
        if (sweep.Attempted >= sweep.Cap)
        {
            sweep.Stopped = true;
        }
    }

    /// <summary>
    /// The keys of <paramref name="keys"/> that no row names, deleted rows included, as its file or its thumbnail. A key any row names is
    /// kept whatever that row's state: the row steps decide when an owned blob goes, never this one.
    /// </summary>
    private async Task<List<string>> FindUnownedAsync(List<string> keys, CancellationToken cancellationToken)
    {
        var owners = await context.Set<FileObject>()
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(file => keys.Contains(file.StorageKey) || (file.ThumbnailStorageKey != null && keys.Contains(file.ThumbnailStorageKey)))
            .Select(file => new { file.StorageKey, file.ThumbnailStorageKey })
            .ToListAsync(cancellationToken);

        // Case-insensitive, as the column's collation compares: a key that matches a row in any case is treated as owned.
        var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var owner in owners)
        {
            owned.Add(owner.StorageKey);
            if (owner.ThumbnailStorageKey is { } thumbnail)
            {
                owned.Add(thumbnail);
            }
        }

        return [.. keys.Where(key => !owned.Contains(key))];
    }

    /// <summary>Deletes each blob of <paramref name="keys"/>; a failure is logged and the next blob is tried.</summary>
    private async Task<int> DeleteBlobsAsync(List<string> keys, CancellationToken cancellationToken)
    {
        var deleted = 0;
        foreach (var key in keys)
        {
            try
            {
                await DeleteBlobAsync(key, cancellationToken);
                deleted++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogBlobDeleteFailed(logger, exception, key);
            }
        }

        return deleted;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete the blobs of file {FileId}; its row stays until a later cleanup run")]
    private static partial void LogRowBlobDeleteFailed(ILogger logger, Exception exception, Guid fileId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete abandoned blob {StorageKey}; a later cleanup run tries again")]
    private static partial void LogBlobDeleteFailed(ILogger logger, Exception exception, string storageKey);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The orphan-blob sweep was skipped: files.FileObjects has no rows, so every stored blob would look unowned; "
            + "a storage root must belong to exactly one database")]
    private static partial void LogOrphanSweepSkippedEmptyTable(ILogger logger);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The orphan-blob sweep stopped without deleting further: {Unowned} of {Examined} examined blobs (last under {Prefix}) are "
            + "named by no row, which suggests the storage root belongs to another database or a restore put them out of step; "
            + "a storage root must belong to exactly one database")]
    private static partial void LogMassOrphanBrake(ILogger logger, long unowned, long examined, string prefix);

    private enum RowState
    {
        Deleted,
        Quarantined,
    }

    /// <summary>One run's orphan sweep: what it examined, what it holds back, what it deleted, and whether it stopped.</summary>
    private sealed class OrphanSweep(long cap)
    {
        public long Cap { get; } = cap;

        public long Examined { get; set; }

        public long Unowned { get; set; }

        public long Attempted { get; set; }

        public int Deleted { get; set; }

        public bool Stopped { get; set; }

        public List<string> Pending { get; } = [];
    }

    /// <summary>A file the row steps may purge: its key and the blobs to delete first.</summary>
    private sealed class Candidate
    {
        public Guid Id { get; init; }

        public string StorageKey { get; init; } = string.Empty;

        public string? ThumbnailStorageKey { get; init; }
    }
}
