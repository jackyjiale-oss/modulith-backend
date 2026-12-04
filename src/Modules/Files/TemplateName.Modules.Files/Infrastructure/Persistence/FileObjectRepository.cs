using Microsoft.EntityFrameworkCore;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Infrastructure.Persistence;

internal sealed class FileObjectRepository(FilesDbContext context) : IFileObjectRepository
{
    public Task<FileObject?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
        => context.Set<FileObject>().SingleOrDefaultAsync(file => file.Id == id, cancellationToken);

    // The soft-delete filter keeps deleted files out of the sum; a nullable sum turns an owner with no files into 0, not an error.
    public async Task<long> GetTotalSizeByOwnerAsync(Guid ownerUserId, CancellationToken cancellationToken)
        => await context.Set<FileObject>()
            .Where(file => file.OwnerUserId == ownerUserId)
            .SumAsync(file => (long?)file.SizeBytes, cancellationToken) ?? 0;

    public void Add(FileObject file) => context.Set<FileObject>().Add(file);

    public void Remove(FileObject file) => context.Set<FileObject>().Remove(file);
}
