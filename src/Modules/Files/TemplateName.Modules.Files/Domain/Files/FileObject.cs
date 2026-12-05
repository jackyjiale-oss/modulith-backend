using TemplateName.Modules.Files.Domain.Files.Events;
using TemplateName.SharedKernel;
using TemplateName.SharedKernel.Auditing;

namespace TemplateName.Modules.Files.Domain.Files;

/// <summary>
/// A stored file and the facts about its bytes. It is created only after the blob is complete, starts <see cref="FileStatus.Scanning"/>
/// and ends <see cref="FileStatus.Available"/> or <see cref="FileStatus.Quarantined"/>.
/// </summary>
[Audited]
internal sealed class FileObject : AggregateRoot<Guid>, IAuditable, ISoftDeletable
{
    // EF Core materializes the aggregate through this constructor; callers use Create.
    private FileObject()
    {
    }

    public Guid OwnerUserId { get; private set; }

    /// <summary>The random name of the blob in the store, never derived from a client value.</summary>
    [AuditIgnore]
    public string StorageKey { get; private set; } = string.Empty;

    /// <summary>The sanitised name the client sent. It is for display only and never forms a path.</summary>
    public string OriginalFileName { get; private set; } = string.Empty;

    public string? DeclaredContentType { get; private set; }

    public string DetectedContentType { get; private set; } = string.Empty;

    public FileKind Kind { get; private set; }

    public long SizeBytes { get; private set; }

    public string ChecksumSha256 { get; private set; } = string.Empty;

    [AuditIgnore]
    public string? ThumbnailStorageKey { get; private set; }

    public int? Width { get; private set; }

    public int? Height { get; private set; }

    public FileStatus Status { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public Guid? CreatedBy { get; private set; }

    public DateTime? UpdatedAt { get; private set; }

    public Guid? UpdatedBy { get; private set; }

    public bool IsDeleted { get; private set; }

    public DateTime? DeletedAt { get; private set; }

    public Guid? DeletedBy { get; private set; }

    public static Result<FileObject> Create(
        Guid ownerUserId,
        string storageKey,
        string originalFileName,
        string? declaredContentType,
        string detectedContentType,
        FileKind kind,
        long sizeBytes,
        string checksumSha256,
        DateTimeOffset now)
    {
        if (sizeBytes < 0)
        {
            return FileErrors.MalformedUpload;
        }

        var file = new FileObject
        {
            Id = SequentialGuid.Create(now),
            OwnerUserId = ownerUserId,
            StorageKey = storageKey,
            OriginalFileName = originalFileName,
            DeclaredContentType = declaredContentType,
            DetectedContentType = detectedContentType,
            Kind = kind,
            SizeBytes = sizeBytes,
            ChecksumSha256 = checksumSha256,
            Status = FileStatus.Scanning,
        };
        file.Raise(new FileUploadedDomainEvent(file.Id));

        return file;
    }

    /// <summary>Ends processing with the file usable. The size and checksum are those of the final stored bytes, after any re-encode.</summary>
    public Result MarkAvailable(long sizeBytes, string checksumSha256, int? width, int? height, string? thumbnailStorageKey)
    {
        if (Status != FileStatus.Scanning)
        {
            return Result.Failure(FileErrors.NotScanning);
        }

        if (sizeBytes < 0)
        {
            return Result.Failure(FileErrors.MalformedUpload);
        }

        SizeBytes = sizeBytes;
        ChecksumSha256 = checksumSha256;
        Width = width;
        Height = height;
        ThumbnailStorageKey = thumbnailStorageKey;
        Status = FileStatus.Available;

        return Result.Success();
    }

    public Result Quarantine()
    {
        if (Status != FileStatus.Scanning)
        {
            return Result.Failure(FileErrors.NotScanning);
        }

        Status = FileStatus.Quarantined;

        return Result.Success();
    }

    /// <summary>Raises the deletion event; the repository's remove performs the soft delete and the cleanup job purges the blob.</summary>
    public Result MarkDeleted()
    {
        Raise(new FileDeletedDomainEvent(Id, OwnerUserId));

        return Result.Success();
    }
}
