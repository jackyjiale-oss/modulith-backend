using TemplateName.Application.Common.Identity;
using TemplateName.Application.Common.Messaging;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Application.Files.Delete;

/// <summary>
/// Soft-deletes a file for its owner or for a caller holding <see cref="FilesPermissions.Delete"/>. Anyone else, a file that never existed
/// and a file that is already deleted (the repository does not load it) all answer <c>files.not_found</c>, never a refusal, so an id's
/// existence is not disclosed; a repeated delete therefore never raises the deletion event a second time. The blobs stay: the cleanup job
/// removes them after the retention period.
/// </summary>
internal sealed class DeleteFileCommandHandler(
    IFileObjectRepository repository,
    IUnitOfWork unitOfWork,
    ICurrentUser currentUser,
    IPermissionChecker permissionChecker) : ICommandHandler<DeleteFileCommand>
{
    public async Task<Result> HandleAsync(DeleteFileCommand command, CancellationToken cancellationToken)
    {
        // The endpoint requires a signed-in caller, so a missing user is a wiring fault, not a client error.
        var callerId = currentUser.UserId
            ?? throw new InvalidOperationException("A delete needs a signed-in caller; the endpoint must require authorization.");

        var file = await repository.GetByIdAsync(command.FileId, cancellationToken);
        if (file is null)
        {
            return Result.Failure(FileErrors.NotFound(command.FileId));
        }

        // The owner needs no permission; anyone else must hold it, and one who does not is told the file does not exist.
        if (file.OwnerUserId != callerId
            && !await permissionChecker.HasPermissionAsync(callerId, FilesPermissions.Delete, cancellationToken))
        {
            return Result.Failure(FileErrors.NotFound(command.FileId));
        }

        var deleted = file.MarkDeleted();
        if (deleted.IsFailure)
        {
            return deleted;
        }

        repository.Remove(file);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }
}
