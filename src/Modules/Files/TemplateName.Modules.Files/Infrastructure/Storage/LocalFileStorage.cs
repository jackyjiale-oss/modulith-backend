using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;

namespace TemplateName.Modules.Files.Infrastructure.Storage;

/// <summary>
/// Keeps the blobs as files under <c>Files:Local:RootPath</c> (see <see cref="FilesStorageStartupCheck"/> for what the host requires of it),
/// one file per key. A write goes to a temporary file in the same root (<c>.partial</c>, which no key can name) and is moved into place, so
/// a crash or a cancelled upload never leaves a half-written blob under a key. Every key is checked against the two shapes of
/// <see cref="FileStorageKeys"/> and then resolved and confirmed to stay inside the root, so a key can never address another path.
/// Stateless, so it is registered as a singleton.
/// </summary>
internal sealed class LocalFileStorage : IFileStorage, ILocalFilePathResolver
{
    private const string PartialFolder = ".partial";
    private const int BufferSize = 81920;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly string _root;

    /// <exception cref="InvalidOperationException">No usable root is configured and the environment is not Development or Testing.</exception>
    public LocalFileStorage(IOptions<FilesOptions> options, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);

        var root = options.Value.ResolveRootPath(environment.ContentRootPath, FilesStorageStartupCheck.IsDevelopmentOrTesting(environment));
        if (root is null || !Path.IsPathFullyQualified(root))
        {
            throw new InvalidOperationException($"{FilesOptions.SectionName}:Local:RootPath is not an absolute path; the storage cannot be used.");
        }

        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var target = Resolve(key);
        cancellationToken.ThrowIfCancellationRequested();

        var partialFolder = Path.Combine(_root, PartialFolder);
        Directory.CreateDirectory(partialFolder);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        var partial = Path.Combine(partialFolder, Guid.NewGuid().ToString("N"));
        try
        {
            await using (var file = new FileStream(
                partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
            {
                await content.CopyToAsync(file, BufferSize, cancellationToken);
                await file.FlushAsync(cancellationToken);
                file.Flush(flushToDisk: true);
            }

            File.Move(partial, target, overwrite: true);
        }
        catch
        {
            TryDelete(partial);
            throw;
        }
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        var path = Resolve(key);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // FileShare.Delete lets a concurrent delete (the cleanup job) succeed on Windows while a download is still reading.
            Stream stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Task.FromResult(stream);
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new FileNotFoundException($"No file is stored under '{key}'.", key, exception);
        }
    }

    public Task MoveAsync(string fromKey, string toKey, CancellationToken cancellationToken)
    {
        var source = Resolve(fromKey);
        var target = Resolve(toKey);
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(source))
        {
            throw new FileNotFoundException($"No file is stored under '{fromKey}'.", fromKey);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        // Without overwrite the move throws IOException when the target exists, so a blob is never replaced.
        File.Move(source, target, overwrite: false);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        var path = Resolve(key);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing was ever stored under this key's folder.
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// The file behind <paramref name="storageKey"/> for a caller that needs a real path (see <see cref="ILocalFilePathResolver"/>). The key
    /// gets the same strict shape check as every other operation and the resolved path must stay inside the root, so neither
    /// <c>.partial</c> nor any path outside the two key shapes can be named. Never throws: anything that goes wrong is a false.
    /// </summary>
    public bool TryGetPath(string storageKey, out string path)
    {
        path = string.Empty;
        if (!FileStorageKeys.IsKey(storageKey))
        {
            return false;
        }

        try
        {
            var candidate = Path.GetFullPath(Path.Combine(_root, storageKey));
            if (!IsInsideRoot(candidate) || !File.Exists(candidate))
            {
                return false;
            }

            path = candidate;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException
            or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // The key has already passed the shape check, so this is the file system refusing the path; "no usable path" is the answer.
            path = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// Deletes the files directly in <c>{root}/.partial</c> last written before <paramref name="cutoff"/>: the leftovers of writes that a
    /// crash interrupted before their cleanup ran. Nothing outside that folder is touched, and a file it cannot delete is skipped.
    /// </summary>
    public Task<int> PurgePartialsAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(_root, PartialFolder);
        var purged = 0;
        if (!Directory.Exists(folder))
        {
            return Task.FromResult(purged);
        }

        var cutoffUtc = cutoff.UtcDateTime;
        foreach (var path in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = false }))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.GetLastWriteTimeUtc(path) >= cutoffUtc)
            {
                continue;
            }

            try
            {
                File.Delete(path);
                purged++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Still open (a write that is somehow still going) or not ours to delete; the next run tries again.
            }
        }

        return Task.FromResult(purged);
    }

    public IAsyncEnumerable<string> ListOlderThanAsync(string prefix, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        if (!FileStorageKeys.IsPrefix(prefix))
        {
            throw new ArgumentException($"'{prefix}' is not a folder of keys (tmp, a year or a month).", nameof(prefix));
        }

        var folder = Path.GetFullPath(Path.Combine(_root, prefix));
        EnsureInsideRoot(folder, prefix);
        return ListOlderThan(prefix, folder, cutoff.UtcDateTime, cancellationToken).ToAsyncEnumerable();
    }

    private IEnumerable<string> ListOlderThan(string prefix, string folder, DateTime cutoffUtc, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        // A year holds its month folders, so it is walked; a month and tmp hold the blobs directly. Anything not shaped like a key is skipped.
        var options = new EnumerationOptions { RecurseSubdirectories = !prefix.Contains('/') && prefix != FileStorageKeys.TemporaryPrefix };
        foreach (var path in Directory.EnumerateFiles(folder, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var key = Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (FileStorageKeys.IsKey(key) && File.GetLastWriteTimeUtc(path) < cutoffUtc)
            {
                yield return key;
            }
        }
    }

    /// <summary>The path of <paramref name="key"/>: the key must have exactly one of the two shapes, and the resolved path must be inside the root.</summary>
    private string Resolve(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!FileStorageKeys.IsKey(key))
        {
            throw new ArgumentException("The key is not a storage key (tmp/{guid} or {yyyy}/{MM}/{guid}).", nameof(key));
        }

        var path = Path.GetFullPath(Path.Combine(_root, key));
        EnsureInsideRoot(path, key);
        return path;
    }

    private void EnsureInsideRoot(string path, string key)
    {
        if (!IsInsideRoot(path))
        {
            throw new ArgumentException($"'{key}' resolves outside the storage root.", nameof(key));
        }
    }

    private bool IsInsideRoot(string path) => path.StartsWith(_root + Path.DirectorySeparatorChar, PathComparison);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The write's own failure is the one to report; a leftover file in .partial is never listed and the cleanup can sweep it.
        }
    }
}
