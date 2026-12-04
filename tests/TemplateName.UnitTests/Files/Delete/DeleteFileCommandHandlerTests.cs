using NSubstitute;
using TemplateName.Application.Common.Identity;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Application.Files.Delete;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Domain.Files.Events;
using TemplateName.SharedKernel;

namespace TemplateName.UnitTests.Files.Delete;

/// <summary>
/// The delete: the owner, or a holder of <c>files.files.delete</c>, soft-deletes a file; everyone else, a missing file and a deleted one
/// (the repository does not load it) get the same <c>files.not_found</c>.
/// </summary>
public sealed class DeleteFileCommandHandlerTests
{
    private static readonly Guid Owner = Guid.Parse("8a1c4f0e-5d2b-4e8a-9f3c-1b2d3e4f5a6b");
    private static readonly Guid Stranger = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly IFileObjectRepository _repository = Substitute.For<IFileObjectRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _currentUser = Substitute.For<ICurrentUser>();
    private readonly IPermissionChecker _permissionChecker = Substitute.For<IPermissionChecker>();
    private readonly DeleteFileCommandHandler _sut;

    public DeleteFileCommandHandlerTests()
    {
        _permissionChecker.HasPermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);
        _sut = new DeleteFileCommandHandler(_repository, _unitOfWork, _currentUser, _permissionChecker);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_owner_deletes_the_file_without_a_permission_check()
    {
        var file = StoredFile();
        _currentUser.UserId.Returns(Owner);

        var result = await _sut.HandleAsync(new DeleteFileCommand(file.Id), Ct);

        result.IsSuccess.ShouldBeTrue();
        file.DomainEvents.OfType<FileDeletedDomainEvent>().ShouldHaveSingleItem().ShouldBe(new FileDeletedDomainEvent(file.Id, Owner));
        _repository.Received(1).Remove(file);
        await _unitOfWork.Received(1).SaveChangesAsync(Ct);
        await _permissionChecker.DidNotReceive().HasPermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Another_user_without_the_permission_gets_not_found_and_nothing_is_removed()
    {
        var file = StoredFile();
        _currentUser.UserId.Returns(Stranger);

        var result = await _sut.HandleAsync(new DeleteFileCommand(file.Id), Ct);

        result.IsFailure.ShouldBeTrue();
        ShouldBeNotFound(result, file.Id);
        file.DomainEvents.OfType<FileDeletedDomainEvent>().ShouldBeEmpty();
        _repository.DidNotReceive().Remove(Arg.Any<FileObject>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        await _permissionChecker.Received(1).HasPermissionAsync(Stranger, FilesPermissions.Delete, Ct);
    }

    [Fact]
    public async Task Another_user_with_the_permission_deletes_the_file()
    {
        var file = StoredFile();
        _currentUser.UserId.Returns(Stranger);
        _permissionChecker.HasPermissionAsync(Stranger, FilesPermissions.Delete, Arg.Any<CancellationToken>()).Returns(true);

        var result = await _sut.HandleAsync(new DeleteFileCommand(file.Id), Ct);

        result.IsSuccess.ShouldBeTrue();
        file.DomainEvents.OfType<FileDeletedDomainEvent>().ShouldHaveSingleItem().OwnerUserId.ShouldBe(Owner);
        _repository.Received(1).Remove(file);
        await _unitOfWork.Received(1).SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_missing_or_already_deleted_file_is_not_found()
    {
        var id = Guid.NewGuid();
        _currentUser.UserId.Returns(Owner);
        _repository.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns((FileObject?)null);

        var result = await _sut.HandleAsync(new DeleteFileCommand(id), Ct);

        ShouldBeNotFound(result, id);
        _repository.DidNotReceive().Remove(Arg.Any<FileObject>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_missing_file_is_not_found_for_a_permission_holder_too()
    {
        var id = Guid.NewGuid();
        _currentUser.UserId.Returns(Stranger);
        _permissionChecker.HasPermissionAsync(Stranger, FilesPermissions.Delete, Arg.Any<CancellationToken>()).Returns(true);
        _repository.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns((FileObject?)null);

        var result = await _sut.HandleAsync(new DeleteFileCommand(id), Ct);

        ShouldBeNotFound(result, id);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_caller_without_an_id_is_a_wiring_fault()
    {
        _currentUser.UserId.Returns((Guid?)null);

        await Should.ThrowAsync<InvalidOperationException>(() => _sut.HandleAsync(new DeleteFileCommand(Guid.NewGuid()), Ct));
    }

    private static void ShouldBeNotFound(Result result, Guid id)
    {
        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("files.not_found");
        result.Error.Parameters!["id"].ShouldBe(id);
    }

    private FileObject StoredFile()
    {
        var file = FileObject.Create(Owner, "2026/12/key", "photo.png", "image/png", "image/png", FileKind.Image, 10, "00", Now).Value;
        _repository.GetByIdAsync(file.Id, Arg.Any<CancellationToken>()).Returns(file);
        return file;
    }
}
