using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Infrastructure.Persistence;

internal sealed class FileObjectConfiguration : IEntityTypeConfiguration<FileObject>
{
    internal const int StorageKeyMaxLength = 200;
    internal const int FileNameMaxLength = 255;
    internal const int ContentTypeMaxLength = 255;
    internal const int ChecksumMaxLength = 64;

    public void Configure(EntityTypeBuilder<FileObject> builder)
    {
        builder.ToTable("FileObjects");
        builder.HasKey(file => file.Id);

        // The application generates the key (an ordered sequential GUID), which the audit trail requires.
        builder.Property(file => file.Id).ValueGeneratedNever();

        builder.Property(file => file.StorageKey).HasMaxLength(StorageKeyMaxLength);
        builder.Property(file => file.OriginalFileName).HasMaxLength(FileNameMaxLength);
        builder.Property(file => file.DeclaredContentType).HasMaxLength(ContentTypeMaxLength);
        builder.Property(file => file.DetectedContentType).HasMaxLength(ContentTypeMaxLength);
        builder.Property(file => file.ChecksumSha256).HasMaxLength(ChecksumMaxLength);
        builder.Property(file => file.ThumbnailStorageKey).HasMaxLength(StorageKeyMaxLength);

        // The byte-backed enums map to tinyint by default; their explicit 1-based values are what is stored.
        builder.Property(file => file.Kind);
        builder.Property(file => file.Status);

        builder.HasIndex(file => file.StorageKey).IsUnique();

        // The owner's list (keyset order: CreatedAt, Id), and the processing and cleanup scans by status.
        builder.HasIndex(file => new { file.OwnerUserId, file.CreatedAt, file.Id });
        builder.HasIndex(file => file.Status);

        builder.Ignore(file => file.DomainEvents);
    }
}
