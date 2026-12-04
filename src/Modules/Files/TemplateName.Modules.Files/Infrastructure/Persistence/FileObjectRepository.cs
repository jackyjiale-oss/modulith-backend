using Microsoft.EntityFrameworkCore;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Infrastructure.Persistence;

internal sealed class FileObjectRepository(FilesDbContext context) : IFileObjectRepository
{
    public Task<FileObject?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
        => context.Set<FileObject>().SingleOrDefaultAsync(file => file.Id == id, cancellationToken);

    public void Add(FileObject file) => context.Set<FileObject>().Add(file);

    public void Remove(FileObject file) => context.Set<FileObject>().Remove(file);
}
