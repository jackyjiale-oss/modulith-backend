using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Contracts;

/// <summary>
/// Lets another module attach a file the Files module owns by its id, so it never reads the Files tables. The call is synchronous inside
/// the process and always current; the caller keeps the id (and a snapshot of what it needs) and listens for
/// <see cref="FileDeletedIntegrationEvent"/> to learn when the file is gone. There is no reference counting: deleting a file does not
/// ask who attached it.
/// </summary>
public interface IFileDirectory
{
    /// <summary>Finds a file the requesting user may attach.</summary>
    /// <param name="fileId">The file id.</param>
    /// <param name="requestingUserId">The user who wants to attach it; only the file's owner may.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>
    /// The file's descriptor, or the <c>files.not_found</c> failure. Failure is the answer for every reason alike (no such file, deleted,
    /// owned by someone else, still being scanned or quarantined), so the answer never tells which, and an id's existence is not disclosed.
    /// </returns>
    Task<Result<FileDescriptor>> GetUsableAsync(Guid fileId, Guid requestingUserId, CancellationToken cancellationToken);
}
