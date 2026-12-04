namespace TemplateName.Modules.Files.Application.Abstractions;

/// <summary>
/// Keeps the bytes of the files (the blobs); the database keeps what they are. Keys are the two shapes of <see cref="FileStorageKeys"/>
/// (<c>tmp/{guid}</c> while an upload is in flight, <c>{yyyy}/{MM}/{guid}</c> once it is accepted), never a client-supplied name; every
/// operation refuses any other key with an <see cref="ArgumentException"/>. Today the file system implements it (<c>Files:Provider</c>).
/// </summary>
internal interface IFileStorage
{
    /// <summary>
    /// Stores <paramref name="content"/> under <paramref name="key"/>, replacing a blob already there. The blob appears whole or not at
    /// all: a failed or cancelled write leaves the previous blob (or none) and no stray file. A provider lets an exception thrown by
    /// <paramref name="content"/> (such as <c>UploadTooLargeException</c>) propagate unwrapped, because the caller tells its failures apart by it.
    /// </summary>
    Task WriteAsync(string key, Stream content, CancellationToken cancellationToken);

    /// <summary>Opens the blob for reading (forward only, asynchronous); the caller disposes the stream. Throws <see cref="FileNotFoundException"/> when there is none.</summary>
    Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Moves a blob to a key that is free and removes the source. Throws <see cref="FileNotFoundException"/> when the source is missing and
    /// <see cref="IOException"/> when <paramref name="toKey"/> is taken: it never replaces a blob.
    /// </summary>
    Task MoveAsync(string fromKey, string toKey, CancellationToken cancellationToken);

    /// <summary>Removes a blob; a missing one is not an error.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// The keys under <paramref name="prefix"/> (<c>tmp</c>, a year such as <c>2026</c>, or a month such as <c>2026/05</c>) whose blob was last written
    /// before <paramref name="cutoff"/>. Anything stored that is not one of the two key shapes is not listed.
    /// </summary>
    IAsyncEnumerable<string> ListOlderThanAsync(string prefix, DateTimeOffset cutoff, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes what failed writes left in the provider's own staging area (a crash mid-write) when it was last written before
    /// <paramref name="cutoff"/>, and returns how many it deleted. It never touches a blob under a key; one it cannot delete (still being
    /// written) is skipped. A provider without a staging area returns zero.
    /// </summary>
    Task<int> PurgePartialsAsync(DateTimeOffset cutoff, CancellationToken cancellationToken);
}
