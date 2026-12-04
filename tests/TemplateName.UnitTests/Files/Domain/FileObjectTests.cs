using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Domain.Files.Events;
using TemplateName.SharedKernel;

namespace TemplateName.UnitTests.Files.Domain;

public sealed class FileObjectTests
{
    private static readonly Guid OwnerId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Create_starts_scanning_and_raises_uploaded()
    {
        var result = FileObject.Create(
            OwnerId, "ab/cd/0123456789abcdef", "holiday.jpg", "image/jpeg", "image/jpeg", FileKind.Image, 1024, "abc123", Now);

        result.IsSuccess.ShouldBeTrue();
        var file = result.Value;
        file.Status.ShouldBe(FileStatus.Scanning);
        file.OwnerUserId.ShouldBe(OwnerId);
        file.StorageKey.ShouldBe("ab/cd/0123456789abcdef");
        file.OriginalFileName.ShouldBe("holiday.jpg");
        file.DeclaredContentType.ShouldBe("image/jpeg");
        file.DetectedContentType.ShouldBe("image/jpeg");
        file.Kind.ShouldBe(FileKind.Image);
        file.SizeBytes.ShouldBe(1024);
        file.ChecksumSha256.ShouldBe("abc123");
        file.Id.ShouldNotBe(Guid.Empty);
        file.IsDeleted.ShouldBeFalse();
        file.DomainEvents.Single().ShouldBe(new FileUploadedDomainEvent(file.Id));
    }

    [Fact]
    public void MarkAvailable_requires_scanning()
    {
        var file = CreateScanning();

        var first = file.MarkAvailable(900, "def456", 640, 480, "ab/cd/thumb");

        first.IsSuccess.ShouldBeTrue();
        file.Status.ShouldBe(FileStatus.Available);
        file.SizeBytes.ShouldBe(900);
        file.ChecksumSha256.ShouldBe("def456");
        file.Width.ShouldBe(640);
        file.Height.ShouldBe(480);
        file.ThumbnailStorageKey.ShouldBe("ab/cd/thumb");

        var second = file.MarkAvailable(900, "def456", null, null, null);

        second.Error.ShouldBe(FileErrors.NotScanning);
        file.Status.ShouldBe(FileStatus.Available);
    }

    [Fact]
    public void Quarantine_requires_scanning()
    {
        var file = CreateScanning();

        var first = file.Quarantine();

        first.IsSuccess.ShouldBeTrue();
        file.Status.ShouldBe(FileStatus.Quarantined);

        file.Quarantine().Error.ShouldBe(FileErrors.NotScanning);
        file.MarkAvailable(1, "x", null, null, null).Error.ShouldBe(FileErrors.NotScanning);
        file.Status.ShouldBe(FileStatus.Quarantined);
    }

    [Fact]
    public void MarkDeleted_raises_deleted_event()
    {
        var file = CreateScanning();

        var result = file.MarkDeleted();

        result.IsSuccess.ShouldBeTrue();
        file.DomainEvents.Last().ShouldBe(new FileDeletedDomainEvent(file.Id, OwnerId));
    }

    [Fact]
    public void Create_rejects_a_negative_size()
    {
        var result = FileObject.Create(
            OwnerId, "ab/cd/key", "a.txt", null, "text/plain", FileKind.Document, -1, "abc", Now);

        result.Error.ShouldBe(FileErrors.MalformedUpload);
    }

    [Fact]
    public void FileErrors_carry_the_documented_codes_and_types()
    {
        FileErrors.TooLarge.ShouldSatisfyAllConditions(
            e => e.Code.ShouldBe("files.too_large"),
            e => e.Type.ShouldBe(ErrorType.PayloadTooLarge));
        FileErrors.TypeNotAllowed.ShouldSatisfyAllConditions(
            e => e.Code.ShouldBe("files.type_not_allowed"),
            e => e.Type.ShouldBe(ErrorType.UnsupportedMediaType));
        FileErrors.ContentMismatch.ShouldSatisfyAllConditions(
            e => e.Code.ShouldBe("files.content_mismatch"),
            e => e.Type.ShouldBe(ErrorType.UnsupportedMediaType));
        FileErrors.MalformedUpload.ShouldSatisfyAllConditions(
            e => e.Code.ShouldBe("files.malformed_upload"),
            e => e.Type.ShouldBe(ErrorType.Validation));
        FileErrors.QuotaExceeded.ShouldSatisfyAllConditions(
            e => e.Code.ShouldBe("files.quota_exceeded"),
            e => e.Type.ShouldBe(ErrorType.Conflict));
        FileErrors.NotAvailable.ShouldSatisfyAllConditions(
            e => e.Code.ShouldBe("files.not_available"),
            e => e.Type.ShouldBe(ErrorType.Conflict));
        FileErrors.NotScanning.ShouldSatisfyAllConditions(
            e => e.Code.ShouldBe("files.not_scanning"),
            e => e.Type.ShouldBe(ErrorType.Conflict));

        var id = Guid.NewGuid();
        var notFound = FileErrors.NotFound(id);
        notFound.Code.ShouldBe("files.not_found");
        notFound.Type.ShouldBe(ErrorType.NotFound);
        notFound.Parameters!["id"].ShouldBe(id);
    }

    private static FileObject CreateScanning() =>
        FileObject.Create(OwnerId, "ab/cd/key", "a.pdf", "application/pdf", "application/pdf", FileKind.Document, 100, "abc", Now).Value;
}
