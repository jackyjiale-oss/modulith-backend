using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Application.Abstractions;

internal interface IFileObjectRepository
{
    Task<FileObject?> GetByIdAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The sum of <see cref="FileObject.SizeBytes"/> over the owner's files that are not deleted (the quota's usage); 0 when there are none.</summary>
    Task<long> GetTotalSizeByOwnerAsync(Guid ownerUserId, CancellationToken cancellationToken);

    void Add(FileObject file);

    /// <summary>Marks the file for removal; the save turns it into a soft delete and the cleanup job purges the row later.</summary>
    void Remove(FileObject file);
}
