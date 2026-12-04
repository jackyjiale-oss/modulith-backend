using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TemplateName.Application.Common.Identity;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Application.Files.Upload;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.SharedKernel;

namespace TemplateName.UnitTests.Files.Upload;

public sealed class UploadFileCommandHandlerTests
{
    private const long ImageMaxBytes = 1_024;
    private const long MaxBytesPerUser = 10_000;

    private static readonly Guid Owner = Guid.Parse("8a1c4f0e-5d2b-4e8a-9f3c-1b2d3e4f5a6b");
    private static readonly byte[] PngHead = Convert.FromHexString("89504E470D0A1A0A0000000D49484452");

    private readonly FakeFileStorage _storage = new();
    private readonly IFileObjectRepository _repository = Substitute.For<IFileObjectRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _currentUser = Substitute.For<ICurrentUser>();
    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2026, 12, 4, 9, 30, 0, TimeSpan.Zero));
    private readonly UploadFileCommandHandler _sut;

    public UploadFileCommandHandlerTests()
    {
        _currentUser.UserId.Returns(Owner);
        _repository.GetTotalSizeByOwnerAsync(Owner, Arg.Any<CancellationToken>()).Returns(0L);
        _sut = new UploadFileCommandHandler(
            _storage,
            _repository,
            _unitOfWork,
            _currentUser,
            Options.Create(TestOptions()),
            _timeProvider,
            NullLogger<UploadFileCommandHandler>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Happy_path_stores_one_blob_and_one_row_scanning()
    {
        var bytes = Png(600);
        var content = new MemoryStream(bytes);
        FileObject? added = null;
        _repository.Add(Arg.Do<FileObject>(file => added = file));

        var result = await _sut.HandleAsync(new UploadFileCommand(content, "holiday.png", "image/png"), Ct);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Status.ShouldBe("Scanning");

        var (key, stored) = _storage.Blobs.ShouldHaveSingleItem();
        key.ShouldStartWith("2026/12/");
        FileStorageKeys.IsKey(key).ShouldBeTrue();
        stored.ShouldBe(bytes);

        added.ShouldNotBeNull();
        result.Value.Id.ShouldBe(added.Id);
        added.OwnerUserId.ShouldBe(Owner);
        added.StorageKey.ShouldBe(key);
        added.OriginalFileName.ShouldBe("holiday.png");
        added.DeclaredContentType.ShouldBe("image/png");
        added.DetectedContentType.ShouldBe("image/png");
        added.Kind.ShouldBe(FileKind.Image);
        added.SizeBytes.ShouldBe(600);
        added.ChecksumSha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        added.Status.ShouldBe(FileStatus.Scanning);
        await _unitOfWork.Received(1).SaveChangesAsync(Ct);

        // The caller owns the content stream; the handler never disposes it.
        content.CanRead.ShouldBeTrue();
    }

    [Fact]
    public async Task Detected_type_is_the_sniffed_one_never_the_client_one()
    {
        FileObject? added = null;
        _repository.Add(Arg.Do<FileObject>(file => added = file));

        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png(100)), "holiday.png", "text/html"), Ct);

        result.IsSuccess.ShouldBeTrue();
        added!.DetectedContentType.ShouldBe("image/png");
        added.DeclaredContentType.ShouldBe("text/html");
    }

    [Theory]
    [InlineData("image/png\r\nX-Injected: 1")]
    [InlineData("image/png\u0000")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public async Task An_unusable_declared_type_is_stored_as_null(string? declaredContentType)
    {
        FileObject? added = null;
        _repository.Add(Arg.Do<FileObject>(file => added = file));

        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png(100)), "holiday.png", declaredContentType), Ct);

        result.IsSuccess.ShouldBeTrue();
        added!.DeclaredContentType.ShouldBeNull();
    }

    [Fact]
    public async Task A_declared_type_longer_than_its_column_is_stored_as_null()
    {
        FileObject? added = null;
        _repository.Add(Arg.Do<FileObject>(file => added = file));
        var declared = "image/" + new string('x', 250);

        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png(100)), "holiday.png", declared), Ct);

        result.IsSuccess.ShouldBeTrue();
        declared.Length.ShouldBe(256);
        added!.DeclaredContentType.ShouldBeNull();
    }

    [Fact]
    public async Task A_hostile_name_is_stored_only_as_a_sanitised_display_name()
    {
        FileObject? added = null;
        _repository.Add(Arg.Do<FileObject>(file => added = file));
        var hostile = "..\\..\\CON‮" + new string('a', 1_000) + ".png";

        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png(100)), hostile, null), Ct);

        result.IsSuccess.ShouldBeTrue();
        added!.OriginalFileName.ShouldBe(FileNames.Sanitise(hostile));
        added.OriginalFileName.Length.ShouldBeLessThanOrEqualTo(FileNames.MaxLength);
        added.OriginalFileName.ShouldNotContain("\\");
        added.OriginalFileName.ShouldNotContain("‮");
        var key = _storage.Blobs.Keys.ShouldHaveSingleItem();
        FileStorageKeys.IsKey(key).ShouldBeTrue();
        key.ShouldNotContain("CON", Case.Insensitive);
    }

    [Fact]
    public async Task Oversize_returns_too_large_and_leaves_no_blob()
    {
        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png((int)ImageMaxBytes + 1)), "big.png", null), Ct);

        result.Error.ShouldBe(FileErrors.TooLarge);
        _storage.Writes.ShouldBe(1);
        _storage.Blobs.ShouldBeEmpty();
        _storage.CleanupTokensWereUncancellable.ShouldBeTrue();
        _repository.DidNotReceive().Add(Arg.Any<FileObject>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Exactly_the_kind_cap_is_accepted()
    {
        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png((int)ImageMaxBytes)), "edge.png", null), Ct);

        result.IsSuccess.ShouldBeTrue();
        _storage.Blobs.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Zero_bytes_returns_malformed_upload_and_leaves_nothing()
    {
        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(), "empty.png", "image/png"), Ct);

        result.Error.ShouldBe(FileErrors.MalformedUpload);
        _storage.Writes.ShouldBe(0);
        _storage.Blobs.ShouldBeEmpty();
        _repository.DidNotReceive().Add(Arg.Any<FileObject>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Mismatched_type_returns_content_mismatch_before_writing()
    {
        var pdf = "%PDF-1.7\n"u8.ToArray();

        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(pdf), "photo.png", "image/png"), Ct);

        result.Error.ShouldBe(FileErrors.ContentMismatch);
        _storage.Writes.ShouldBe(0);
        _repository.DidNotReceive().Add(Arg.Any<FileObject>());
        await _repository.DidNotReceive().GetTotalSizeByOwnerAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_type_off_the_allowlist_returns_type_not_allowed_before_writing()
    {
        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream("<svg/>"u8.ToArray()), "vector.svg", null), Ct);

        result.Error.ShouldBe(FileErrors.TypeNotAllowed);
        _storage.Writes.ShouldBe(0);
    }

    [Fact]
    public async Task The_extension_is_matched_on_the_raw_name()
    {
        // Sanitising would drop the trailing dot and expose ".png"; the check uses what the client sent, so it is refused.
        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png(100)), "photo.png.", null), Ct);

        result.Error.ShouldBe(FileErrors.TypeNotAllowed);
        _storage.Writes.ShouldBe(0);
    }

    [Fact]
    public async Task Quota_exceeded_returns_409()
    {
        _repository.GetTotalSizeByOwnerAsync(Owner, Arg.Any<CancellationToken>()).Returns(MaxBytesPerUser);

        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png(100)), "holiday.png", null), Ct);

        result.Error.ShouldBe(FileErrors.QuotaExceeded);
        result.Error.Type.ShouldBe(ErrorType.Conflict);
        _storage.Writes.ShouldBe(0);
        _repository.DidNotReceive().Add(Arg.Any<FileObject>());
    }

    [Fact]
    public async Task Quota_exceeded_by_the_received_bytes_returns_409_and_deletes_the_blob()
    {
        _repository.GetTotalSizeByOwnerAsync(Owner, Arg.Any<CancellationToken>()).Returns(MaxBytesPerUser - 99);

        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png(100)), "holiday.png", null), Ct);

        result.Error.ShouldBe(FileErrors.QuotaExceeded);
        _storage.Writes.ShouldBe(1);
        _storage.Blobs.ShouldBeEmpty();
        _storage.CleanupTokensWereUncancellable.ShouldBeTrue();
        _repository.DidNotReceive().Add(Arg.Any<FileObject>());
    }

    [Fact]
    public async Task Filling_the_quota_exactly_is_accepted()
    {
        _repository.GetTotalSizeByOwnerAsync(Owner, Arg.Any<CancellationToken>()).Returns(MaxBytesPerUser - 100);

        var result = await _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png(100)), "holiday.png", null), Ct);

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Save_failure_deletes_the_blob()
    {
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("database down"));

        await Should.ThrowAsync<InvalidOperationException>(
            () => _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png(100)), "holiday.png", null), Ct));

        _storage.Writes.ShouldBe(1);
        _storage.Moves.ShouldBe(1);
        _storage.Blobs.ShouldBeEmpty();
        _storage.CleanupTokensWereUncancellable.ShouldBeTrue();
    }

    [Fact]
    public async Task Move_failure_deletes_the_temporary_blob()
    {
        _storage.FailMoves = true;

        await Should.ThrowAsync<IOException>(
            () => _sut.HandleAsync(new UploadFileCommand(new MemoryStream(Png(100)), "holiday.png", null), Ct));

        _storage.Blobs.ShouldBeEmpty();
        _repository.DidNotReceive().Add(Arg.Any<FileObject>());
    }

    [Fact]
    public async Task Cancellation_deletes_the_temporary_blob()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var content = new SlowStream(Png(700), cancellation);

        await Should.ThrowAsync<OperationCanceledException>(
            () => _sut.HandleAsync(new UploadFileCommand(content, "holiday.png", null), cancellation.Token));

        // The fake storage keeps a partial blob from the moment a write starts, so only the handler's cleanup removes it.
        _storage.Writes.ShouldBe(1);
        _storage.Blobs.ShouldBeEmpty();
        _storage.CleanupTokensWereUncancellable.ShouldBeTrue();
        _repository.DidNotReceive().Add(Arg.Any<FileObject>());
    }

    [Fact]
    public async Task An_anonymous_caller_is_refused_before_anything_is_read()
    {
        _currentUser.UserId.Returns((Guid?)null);
        var content = new MemoryStream(Png(100));

        await Should.ThrowAsync<InvalidOperationException>(
            () => _sut.HandleAsync(new UploadFileCommand(content, "holiday.png", null), Ct));

        content.Position.ShouldBe(0);
        _storage.Writes.ShouldBe(0);
    }

    private static FilesOptions TestOptions() => new()
    {
        Kinds =
        {
            [FileKind.Image] = new FileKindOptions { Extensions = ["png", "jpg"], MaxBytes = ImageMaxBytes },
            [FileKind.Document] = new FileKindOptions { Extensions = ["pdf", "txt"], MaxBytes = 2_048 },
            [FileKind.Video] = new FileKindOptions { Extensions = ["mp4"], MaxBytes = 4_096 },
        },
        MaxBytesPerUser = MaxBytesPerUser,
    };

    /// <summary>A PNG signature followed by filler, <paramref name="length"/> bytes in all.</summary>
    private static byte[] Png(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        PngHead.CopyTo(bytes, 0);
        return bytes;
    }

    /// <summary>
    /// Keeps blobs in memory. Unlike the real store, a write shows its key from the moment it starts (a partial blob), so a test sees
    /// whether the handler cleans up after a failed or cancelled write rather than relying on the store's atomicity.
    /// </summary>
    private sealed class FakeFileStorage : IFileStorage
    {
        private readonly ConcurrentQueue<CancellationToken> _cleanupTokens = new();

        public Dictionary<string, byte[]> Blobs { get; } = [];

        public int Writes { get; private set; }

        public int Moves { get; private set; }

        public bool FailMoves { get; set; }

        public bool CleanupTokensWereUncancellable => !_cleanupTokens.IsEmpty && _cleanupTokens.All(token => !token.CanBeCanceled);

        public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
        {
            FileStorageKeys.IsKey(key).ShouldBeTrue();
            Writes++;
            Blobs[key] = [];
            using var buffer = new MemoryStream();
            var chunk = new byte[64];
            int read;
            while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
            {
                buffer.Write(chunk, 0, read);
                Blobs[key] = buffer.ToArray();
            }
        }

        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new MemoryStream(Blobs[key]));

        public Task MoveAsync(string fromKey, string toKey, CancellationToken cancellationToken)
        {
            FileStorageKeys.IsKey(toKey).ShouldBeTrue();
            Moves++;
            if (FailMoves)
            {
                throw new IOException("disk full");
            }

            Blobs[toKey] = Blobs[fromKey];
            Blobs.Remove(fromKey);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            _cleanupTokens.Enqueue(cancellationToken);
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

    /// <summary>
    /// Hands out <c>prefix</c> (more than the handler's head, so the write begins), then cancels the request and waits for the
    /// cancellation, as an aborted client does.
    /// </summary>
    private sealed class SlowStream(byte[] prefix, CancellationTokenSource cancellation) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < prefix.Length)
            {
                var take = Math.Min(Math.Min(buffer.Length, 100), prefix.Length - _position);
                prefix.AsSpan(_position, take).CopyTo(buffer.Span);
                _position += take;
                return take;
            }

            await cancellation.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Only asynchronous reads.");

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
