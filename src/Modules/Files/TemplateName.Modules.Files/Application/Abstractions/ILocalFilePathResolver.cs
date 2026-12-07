namespace TemplateName.Modules.Files.Application.Abstractions;

/// <summary>
/// Tells where a stored blob lives as a file the process can read directly, for a tool that needs a real path (the video poster generator
/// hands one to ffmpeg). A storage that is not a folder on disk (a future cloud provider) does not implement it, and the caller copies the
/// blob to a temporary file instead.
/// </summary>
internal interface ILocalFilePathResolver
{
    /// <summary>
    /// True only for a blob that exists in a folder the process can read directly; <paramref name="path"/> is then an absolute path under the
    /// storage root. Never throws: false, with <paramref name="path"/> empty, for a key that is not one of the two storage key shapes, a key
    /// that resolves outside the root or a file that does not exist. The caller only reads the file and never writes or deletes it.
    /// </summary>
    bool TryGetPath(string storageKey, out string path);
}
