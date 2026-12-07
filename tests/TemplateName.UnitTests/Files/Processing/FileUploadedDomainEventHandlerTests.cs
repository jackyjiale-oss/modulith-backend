using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using SkiaSharp;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Application.Processing;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Domain.Files.Events;
using TemplateName.Modules.Files.Infrastructure.Processing;
using TemplateName.UnitTests.Application;

namespace TemplateName.UnitTests.Files.Processing;

/// <summary>
/// The outbox handler that finishes an upload: scan, then (for an image) re-encode and thumbnail with the real SkiaSharp processor,
/// over in-memory storage and a substituted repository and unit of work.
/// </summary>
public sealed class FileUploadedDomainEventHandlerTests
{
    private const int ThumbnailLongEdge = 32;

    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 30, 0, TimeSpan.Zero);

    private readonly FakeFileStorage _storage = new();
    private readonly IFileObjectRepository _repository = Substitute.For<IFileObjectRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IFileScanner _scanner = Substitute.For<IFileScanner>();
    private readonly FakeTimeProvider _timeProvider = new(Now);
    private readonly FilesOptions _options = new()
    {
        Images = new ImageOptions { MaxPixels = 4_000_000, ThumbnailLongEdge = ThumbnailLongEdge },
    };

    private readonly RecordingLogger<FileUploadedDomainEventHandler> _logger = new();

    private IImageProcessor? _imageProcessor;
    private IVideoPosterGenerator _posters = new NoVideoPosterGenerator();

    public FileUploadedDomainEventHandlerTests()
    {
        _scanner.ScanAsync(Arg.Any<Stream>(), Arg.Any<CancellationToken>()).Returns(ScanVerdict.Clean);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Infected_file_is_quarantined()
    {
        var file = Stored(ImageFixtures.Jpeg(64, 64), "image/jpeg", FileKind.Image);
        _scanner.ScanAsync(Arg.Any<Stream>(), Arg.Any<CancellationToken>()).Returns(ScanVerdict.Infected);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Quarantined);
        _storage.Blobs.Count.ShouldBe(1);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_scanner_reads_the_stored_bytes()
    {
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.4 scanned");
        var file = Stored(bytes, "application/pdf", FileKind.Document);
        byte[]? scanned = null;
        _scanner.ScanAsync(Arg.Do<Stream>(stream => scanned = ReadAll(stream)), Arg.Any<CancellationToken>()).Returns(ScanVerdict.Clean);

        await HandleAsync(file);

        scanned.ShouldBe(bytes);
    }

    [Fact]
    public async Task Over_pixel_cap_image_is_quarantined_without_decoding()
    {
        var file = Stored(ImageFixtures.PngHeaderOnly(100_000, 100_000), "image/png", FileKind.Image);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Quarantined);
        file.ThumbnailStorageKey.ShouldBeNull();
        _storage.Blobs.Count.ShouldBe(1);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Image_is_reencoded_without_exif_and_gets_a_thumbnail()
    {
        var source = ImageFixtures.WithExif(ImageFixtures.Jpeg(200, 100), orientation: 1);
        var file = Stored(source, "image/jpeg", FileKind.Image);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        var stored = _storage.Blobs[file.StorageKey];
        ImageFixtures.Contains(stored, "Exif\0\0"u8).ShouldBeFalse();
        ImageFixtures.Contains(stored, Encoding.ASCII.GetBytes(ImageFixtures.ExifMarker)).ShouldBeFalse();
        ImageFixtures.HasApp1(stored).ShouldBeFalse();

        file.ThumbnailStorageKey.ShouldNotBeNull();
        file.ThumbnailStorageKey.ShouldStartWith("2026/12/");
        FileStorageKeys.IsKey(file.ThumbnailStorageKey).ShouldBeTrue();
        using var thumbnail = SKCodec.Create(new MemoryStream(_storage.Blobs[file.ThumbnailStorageKey]));
        thumbnail.EncodedFormat.ShouldBe(SKEncodedImageFormat.Webp);
        thumbnail.Info.Width.ShouldBe(ThumbnailLongEdge);
        thumbnail.Info.Height.ShouldBe(ThumbnailLongEdge / 2);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Orientation_is_applied()
    {
        var file = Stored(ImageFixtures.WithExif(ImageFixtures.Jpeg(200, 100), orientation: 6), "image/jpeg", FileKind.Image);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        file.Width.ShouldBe(100);
        file.Height.ShouldBe(200);
        using var codec = SKCodec.Create(new MemoryStream(_storage.Blobs[file.StorageKey]));
        codec.Info.Width.ShouldBe(100);
        codec.Info.Height.ShouldBe(200);
        codec.EncodedOrigin.ShouldBe(SKEncodedOrigin.TopLeft);
    }

    [Fact]
    public async Task Final_size_and_checksum_describe_the_stored_bytes()
    {
        var source = ImageFixtures.WithTrailingPayload(ImageFixtures.WithExif(ImageFixtures.Jpeg(120, 80), orientation: 1));
        var file = Stored(source, "image/jpeg", FileKind.Image);

        await HandleAsync(file);

        var stored = _storage.Blobs[file.StorageKey];
        stored.ShouldNotBe(source);
        file.SizeBytes.ShouldBe(stored.Length);
        file.ChecksumSha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(stored)));
        file.Width.ShouldBe(120);
        file.Height.ShouldBe(80);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handler_is_idempotent_when_the_status_is_not_scanning(bool available)
    {
        var source = ImageFixtures.Jpeg(64, 64);
        var file = Stored(source, "image/jpeg", FileKind.Image);
        if (available)
        {
            file.MarkAvailable(source.Length, "already", 64, 64, null);
        }
        else
        {
            file.Quarantine();
        }

        await HandleAsync(file);

        file.Status.ShouldBe(available ? FileStatus.Available : FileStatus.Quarantined);
        _storage.Blobs[file.StorageKey].ShouldBe(source);
        _storage.Blobs.Count.ShouldBe(1);
        await _scanner.DidNotReceiveWithAnyArgs().ScanAsync(default!, Ct);
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task Handler_ignores_a_missing_or_deleted_file()
    {
        // The repository's soft-delete filter hides a deleted file, so both cases read as no file.
        var id = Guid.NewGuid();
        _repository.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns((FileObject?)null);

        await Sut().HandleAsync(new FileUploadedDomainEvent(id), Ct);

        await _scanner.DidNotReceiveWithAnyArgs().ScanAsync(default!, Ct);
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync(Ct);
        _storage.Writes.ShouldBe(0);
    }

    [Theory]
    [InlineData("application/pdf", (int)FileKind.Document)]
    [InlineData("video/mp4", (int)FileKind.Video)]
    public async Task Document_and_video_become_available_untouched(string contentType, int kind)
    {
        var bytes = Encoding.ASCII.GetBytes($"{contentType} bytes that are never rewritten");
        var file = Stored(bytes, contentType, (FileKind)kind);
        var checksum = file.ChecksumSha256;
        _imageProcessor = Substitute.For<IImageProcessor>();

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        file.SizeBytes.ShouldBe(bytes.Length);
        file.ChecksumSha256.ShouldBe(checksum);
        file.Width.ShouldBeNull();
        file.Height.ShouldBeNull();
        file.ThumbnailStorageKey.ShouldBeNull();
        _storage.Blobs[file.StorageKey].ShouldBe(bytes);
        _storage.Writes.ShouldBe(0);
        await _imageProcessor.DidNotReceiveWithAnyArgs().ReencodeAsync(default!, default!, Ct);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Gif_is_stored_as_is_and_gets_a_thumbnail()
    {
        var file = Stored(ImageFixtures.Gif, "image/gif", FileKind.Image);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        _storage.Blobs[file.StorageKey].ShouldBe(ImageFixtures.Gif);
        file.SizeBytes.ShouldBe(ImageFixtures.Gif.Length);
        file.ChecksumSha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(ImageFixtures.Gif)));
        file.Width.ShouldBe(1);
        file.Height.ShouldBe(1);
        file.ThumbnailStorageKey.ShouldNotBeNull();
        _storage.Blobs.ShouldContainKey(file.ThumbnailStorageKey);
    }

    [Fact]
    public async Task Corrupt_image_is_quarantined()
    {
        var source = ImageFixtures.CorruptJpeg();
        var file = Stored(source, "image/jpeg", FileKind.Image);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Quarantined);
        _storage.Blobs.Count.ShouldBe(1);
        _storage.Blobs[file.StorageKey].ShouldBe(source);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Thumbnail_never_upscales()
    {
        var file = Stored(ImageFixtures.Png(20, 10), "image/png", FileKind.Image);

        await HandleAsync(file);

        using var thumbnail = SKCodec.Create(new MemoryStream(_storage.Blobs[file.ThumbnailStorageKey!]));
        thumbnail.Info.Width.ShouldBe(20);
        thumbnail.Info.Height.ShouldBe(10);
    }

    [Fact]
    public async Task A_trailing_payload_after_the_image_is_dropped()
    {
        var file = Stored(ImageFixtures.WithTrailingPayload(ImageFixtures.Png(50, 50)), "image/png", FileKind.Image);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        ImageFixtures.Contains(_storage.Blobs[file.StorageKey], Encoding.ASCII.GetBytes(ImageFixtures.TrailingPayload)).ShouldBeFalse();
    }

    [Fact]
    public async Task Unexpected_exceptions_propagate_for_outbox_retry()
    {
        var source = ImageFixtures.Jpeg(64, 64);
        var file = Stored(source, "image/jpeg", FileKind.Image);
        _imageProcessor = Substitute.For<IImageProcessor>();
        _imageProcessor.ReencodeAsync(Arg.Any<Stream>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("disk gone"));

        await Should.ThrowAsync<IOException>(() => HandleAsync(file));

        file.Status.ShouldBe(FileStatus.Scanning);
        _storage.Blobs[file.StorageKey].ShouldBe(source);
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_scanning_file_whose_blob_is_missing_is_quarantined_without_an_exception()
    {
        // The ambiguous commit: the upload's save threw after the database committed, so the upload deleted the blob and the row stayed.
        var file = Stored(ImageFixtures.Jpeg(64, 64), "image/jpeg", FileKind.Image);
        _storage.Blobs.Remove(file.StorageKey);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Quarantined);
        file.ThumbnailStorageKey.ShouldBeNull();
        _storage.Blobs.ShouldBeEmpty();
        await _scanner.DidNotReceiveWithAnyArgs().ScanAsync(default!, Ct);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_storage_failure_other_than_a_missing_blob_propagates_for_outbox_retry()
    {
        var file = Stored(Encoding.ASCII.GetBytes("%PDF-1.4"), "application/pdf", FileKind.Document);
        _storage.OpenReadFailure = new IOException("share unreachable");

        await Should.ThrowAsync<IOException>(() => HandleAsync(file));

        file.Status.ShouldBe(FileStatus.Scanning);
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_failed_save_removes_the_new_thumbnail_and_propagates()
    {
        var file = Stored(ImageFixtures.Png(40, 40), "image/png", FileKind.Image);
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("database down"));

        await Should.ThrowAsync<InvalidOperationException>(() => HandleAsync(file));

        _storage.Blobs.Keys.ShouldBe([file.StorageKey]);
        _storage.CleanupTokensWereUncancellable.ShouldBeTrue();
    }

    [Fact]
    public async Task Video_without_a_poster_stays_available_without_a_thumbnail()
    {
        var bytes = Encoding.ASCII.GetBytes("video bytes that are never rewritten");
        var file = Stored(bytes, "video/mp4", FileKind.Video);
        var checksum = file.ChecksumSha256;
        var generator = Substitute.For<IVideoPosterGenerator>();
        generator.CreatePosterAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((Stream?)null);
        _posters = generator;

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        file.SizeBytes.ShouldBe(bytes.Length);
        file.ChecksumSha256.ShouldBe(checksum);
        file.Width.ShouldBeNull();
        file.Height.ShouldBeNull();
        file.ThumbnailStorageKey.ShouldBeNull();
        _storage.Blobs[file.StorageKey].ShouldBe(bytes);
        _storage.Writes.ShouldBe(0);
        await generator.Received(1).CreatePosterAsync(file.StorageKey, "video/mp4", Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_generator_returning_null_does_not_log_a_warning()
    {
        var file = Stored(Encoding.ASCII.GetBytes("video"), "video/mp4", FileKind.Video);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        _logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Video_with_a_poster_gets_a_thumbnail_and_no_dimensions()
    {
        var bytes = Encoding.ASCII.GetBytes("video bytes that are never rewritten");
        var file = Stored(bytes, "video/mp4", FileKind.Video);
        var checksum = file.ChecksumSha256;
        var poster = new TrackingStream(ImageFixtures.Png(160, 90));
        _posters = PosterReturning(poster);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        file.ThumbnailStorageKey.ShouldNotBeNull();
        file.ThumbnailStorageKey.ShouldStartWith("2026/12/");
        FileStorageKeys.IsKey(file.ThumbnailStorageKey).ShouldBeTrue();
        using var thumbnail = SKCodec.Create(new MemoryStream(_storage.Blobs[file.ThumbnailStorageKey]));
        thumbnail.EncodedFormat.ShouldBe(SKEncodedImageFormat.Webp);
        thumbnail.Info.Width.ShouldBe(ThumbnailLongEdge);
        file.Width.ShouldBeNull();
        file.Height.ShouldBeNull();
        file.SizeBytes.ShouldBe(bytes.Length);
        file.ChecksumSha256.ShouldBe(checksum);
        _storage.Blobs[file.StorageKey].ShouldBe(bytes);
        _storage.Blobs.Count.ShouldBe(2);
        poster.Disposed.ShouldBeTrue();
        _logger.Entries.ShouldBeEmpty();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_generator_failure_is_not_fatal(bool posterException)
    {
        var bytes = Encoding.ASCII.GetBytes("video");
        var file = Stored(bytes, "video/mp4", FileKind.Video);
        var generator = Substitute.For<IVideoPosterGenerator>();
        Exception failure = posterException
            ? new VideoPosterException("ffmpeg exited with 183")
            : new InvalidOperationException("boom");
        generator.CreatePosterAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        _posters = generator;

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        file.ThumbnailStorageKey.ShouldBeNull();
        _storage.Writes.ShouldBe(0);
        _storage.Blobs[file.StorageKey].ShouldBe(bytes);
        var warning = _logger.Entries.ShouldHaveSingleItem();
        warning.Level.ShouldBe(LogLevel.Warning);
        warning.Message.ShouldContain(failure.Message);
        _logger.Exceptions.ShouldBe([failure]);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_frame_over_the_pixel_cap_is_not_fatal()
    {
        var file = Stored(Encoding.ASCII.GetBytes("video"), "video/mp4", FileKind.Video);
        var poster = new TrackingStream(ImageFixtures.PngHeaderOnly(100_000, 100_000));
        _posters = PosterReturning(poster);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        file.ThumbnailStorageKey.ShouldBeNull();
        _storage.Writes.ShouldBe(0);
        _logger.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);
        poster.Disposed.ShouldBeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_truncated_frame_is_not_fatal()
    {
        var file = Stored(Encoding.ASCII.GetBytes("video"), "video/mp4", FileKind.Video);
        // The signature and the IHDR chunk (8 + 4 + 4 + 13 + 4 bytes), with everything after them cut off.
        var poster = new TrackingStream(ImageFixtures.PngHeaderOnly(16, 16).AsSpan(0, 33).ToArray());
        _posters = PosterReturning(poster);

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        file.ThumbnailStorageKey.ShouldBeNull();
        _storage.Writes.ShouldBe(0);
        _logger.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);
        _logger.Exceptions.ShouldHaveSingleItem().ShouldBeOfType<ImageProcessingException>();
        poster.Disposed.ShouldBeTrue();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cancellation_propagates_and_nothing_is_saved()
    {
        var file = Stored(Encoding.ASCII.GetBytes("video"), "video/mp4", FileKind.Video);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var generator = Substitute.For<IVideoPosterGenerator>();
        generator.CreatePosterAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<Stream?>>(_ =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });
        _posters = generator;

        await Should.ThrowAsync<OperationCanceledException>(
            () => Sut().HandleAsync(new FileUploadedDomainEvent(file.Id), cancellation.Token));

        file.Status.ShouldBe(FileStatus.Scanning);
        file.ThumbnailStorageKey.ShouldBeNull();
        _storage.Blobs.Keys.ShouldBe([file.StorageKey]);
        _logger.Entries.ShouldBeEmpty();
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_cancellation_that_is_not_the_handlers_own_is_a_poster_failure()
    {
        // A timer or a child process inside the generator can end in an OperationCanceledException while the outbox's token is still live.
        var bytes = Encoding.ASCII.GetBytes("video");
        var file = Stored(bytes, "video/mp4", FileKind.Video);
        var generator = Substitute.For<IVideoPosterGenerator>();
        var foreign = new OperationCanceledException("a timer inside the generator");
        generator.CreatePosterAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(foreign);
        _posters = generator;

        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        file.ThumbnailStorageKey.ShouldBeNull();
        _storage.Blobs[file.StorageKey].ShouldBe(bytes);
        _logger.Entries.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Warning);
        _logger.Exceptions.ShouldBe([foreign]);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_redelivered_video_does_nothing()
    {
        var file = Stored(Encoding.ASCII.GetBytes("video"), "video/mp4", FileKind.Video);
        var generator = Substitute.For<IVideoPosterGenerator>();
        generator.CreatePosterAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => new MemoryStream(ImageFixtures.Png(64, 36)));
        _posters = generator;

        await HandleAsync(file);
        var thumbnailKey = file.ThumbnailStorageKey;
        await HandleAsync(file);

        file.Status.ShouldBe(FileStatus.Available);
        file.ThumbnailStorageKey.ShouldBe(thumbnailKey);
        _storage.Writes.ShouldBe(1);
        await generator.Received(1).CreatePosterAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_failed_save_deletes_the_video_thumbnail()
    {
        var file = Stored(Encoding.ASCII.GetBytes("video"), "video/mp4", FileKind.Video);
        var poster = new TrackingStream(ImageFixtures.Png(64, 36));
        _posters = PosterReturning(poster);
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("database down"));

        await Should.ThrowAsync<InvalidOperationException>(() => HandleAsync(file));

        _storage.Blobs.Keys.ShouldBe([file.StorageKey]);
        _storage.CleanupTokensWereUncancellable.ShouldBeTrue();
        poster.Disposed.ShouldBeTrue();
        _logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_pass_through_scanner_reports_every_file_clean()
    {
        var verdict = await new PassThroughFileScanner().ScanAsync(new MemoryStream([1, 2, 3]), Ct);

        verdict.ShouldBe(ScanVerdict.Clean);
    }

    private static IVideoPosterGenerator PosterReturning(Stream poster)
    {
        var generator = Substitute.For<IVideoPosterGenerator>();
        generator.CreatePosterAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(poster);
        return generator;
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>A file in <see cref="FileStatus.Scanning"/> whose bytes are in the store and which the repository returns.</summary>
    private FileObject Stored(byte[] bytes, string contentType, FileKind kind)
    {
        var key = FileStorageKeys.NewFinal(Now);
        _storage.Blobs[key] = bytes;
        var file = FileObject.Create(
            Guid.NewGuid(), key, "upload", contentType, contentType, kind, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)), Now).Value;
        _repository.GetByIdAsync(file.Id, Arg.Any<CancellationToken>()).Returns(file);
        return file;
    }

    private Task HandleAsync(FileObject file) => Sut().HandleAsync(new FileUploadedDomainEvent(file.Id), Ct);

    private FileUploadedDomainEventHandler Sut() => new(
        _repository,
        _unitOfWork,
        _storage,
        _scanner,
        _imageProcessor ?? new ImageProcessor(Options.Create(_options)),
        _posters,
        _timeProvider,
        _logger);

    /// <summary>A poster stream that records whether the handler disposed it.</summary>
    private sealed class TrackingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>Keeps blobs in memory and records the tokens of deletes, which only a cleanup issues here.</summary>
    private sealed class FakeFileStorage : IFileStorage
    {
        private readonly List<CancellationToken> _cleanupTokens = [];

        public Dictionary<string, byte[]> Blobs { get; } = [];

        public int Writes { get; private set; }

        public bool CleanupTokensWereUncancellable => _cleanupTokens.Count > 0 && _cleanupTokens.All(token => !token.CanBeCanceled);

        public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
        {
            FileStorageKeys.IsKey(key).ShouldBeTrue();
            Writes++;
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            Blobs[key] = buffer.ToArray();
        }

        /// <summary>When set, every open throws it, as an unreachable store does.</summary>
        public Exception? OpenReadFailure { get; set; }

        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
            => OpenReadFailure is not null ? throw OpenReadFailure
            : Blobs.TryGetValue(key, out var bytes)
                ? Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))
                : throw new FileNotFoundException(key);

        public Task MoveAsync(string fromKey, string toKey, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            _cleanupTokens.Add(cancellationToken);
            Blobs.Remove(key);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<string> ListOlderThanAsync(
            string prefix, DateTimeOffset cutoff, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<int> PurgePartialsAsync(DateTimeOffset cutoff, CancellationToken cancellationToken) => Task.FromResult(0);
    }
}
