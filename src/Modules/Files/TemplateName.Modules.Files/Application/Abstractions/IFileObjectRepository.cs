using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Application.Abstractions;

internal interface IFileObjectRepository
{
    Task<FileObject?> GetByIdAsync(Guid id, CancellationToken cancellationToken);

    void Add(FileObject file);

    /// <summary>Marks the file for removal; the save turns it into a soft delete and the cleanup job purges the row later.</summary>
    void Remove(FileObject file);
}
