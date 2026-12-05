using System.Security.Cryptography;
using TemplateName.Modules.Files.Application.Files.Upload;

namespace TemplateName.UnitTests.Files.Upload;

public sealed class LimitedHashingStreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reading_to_the_end_counts_the_bytes_and_hashes_them()
    {
        var input = RandomBytes(10_000);
        await using var sut = new LimitedHashingStream(new MemoryStream(input), maxBytes: 10_000);

        await sut.CopyToAsync(Stream.Null, Ct);

        sut.BytesRead.ShouldBe(10_000);
        sut.ChecksumHex().ShouldBe(Convert.ToHexStringLower(SHA256.HashData(input)));
        sut.ChecksumHex().Length.ShouldBe(64);
        sut.ChecksumHex().ShouldBe(sut.ChecksumHex().ToLowerInvariant());
    }

    [Fact]
    public void The_checksum_of_nothing_is_the_sha256_of_nothing()
    {
        using var sut = new LimitedHashingStream(new MemoryStream(), maxBytes: 10);

        sut.ReadByte().ShouldBe(-1);

        sut.BytesRead.ShouldBe(0);
        sut.ChecksumHex().ShouldBe(Convert.ToHexStringLower(SHA256.HashData([])));
    }

    [Fact]
    public async Task Bytes_read_is_right_across_partial_reads()
    {
        var input = RandomBytes(100);
        await using var sut = new LimitedHashingStream(new TrickleStream(input, chunk: 3), maxBytes: 100);
        var buffer = new byte[7];
        var total = 0;

        int read;
        while ((read = await sut.ReadAsync(buffer, Ct)) > 0)
        {
            read.ShouldBeLessThanOrEqualTo(3);
            total += read;
            sut.BytesRead.ShouldBe(total);
        }

        total.ShouldBe(100);
        sut.ChecksumHex().ShouldBe(Convert.ToHexStringLower(SHA256.HashData(input)));
    }

    [Fact]
    public void Synchronous_reads_count_and_hash_too()
    {
        var input = RandomBytes(50);
        using var sut = new LimitedHashingStream(new TrickleStream(input, chunk: 4), maxBytes: 50);
        var buffer = new byte[16];

        while (sut.Read(buffer, 0, buffer.Length) > 0)
        {
        }

        sut.BytesRead.ShouldBe(50);
        sut.ChecksumHex().ShouldBe(Convert.ToHexStringLower(SHA256.HashData(input)));
    }

    [Fact]
    public async Task Exactly_the_cap_is_accepted()
    {
        await using var sut = new LimitedHashingStream(new MemoryStream(RandomBytes(64)), maxBytes: 64);

        await sut.CopyToAsync(Stream.Null, Ct);

        sut.BytesRead.ShouldBe(64);
    }

    [Fact]
    public async Task The_cap_counts_the_bytes_received_not_the_declared_length()
    {
        // The inner stream claims 10 bytes but delivers 1,000: only what arrives counts.
        var inner = new LyingLengthStream(RandomBytes(1_000), declaredLength: 10);
        await using var sut = new LimitedHashingStream(inner, maxBytes: 100);

        await Should.ThrowAsync<UploadTooLargeException>(() => sut.CopyToAsync(Stream.Null, Ct));
    }

    [Fact]
    public async Task The_read_that_crosses_the_cap_throws_before_the_rest_is_read()
    {
        var inner = new EndlessStream();
        await using var sut = new LimitedHashingStream(inner, maxBytes: 100);
        var buffer = new byte[64];

        (await sut.ReadAsync(buffer, Ct)).ShouldBe(64);
        await Should.ThrowAsync<UploadTooLargeException>(() => sut.ReadExactlyAsync(buffer, Ct).AsTask());

        inner.Delivered.ShouldBeLessThanOrEqualTo(128);
    }

    [Fact]
    public async Task The_head_is_counted_hashed_and_returned_before_the_rest()
    {
        var head = RandomBytes(10);
        var rest = RandomBytes(30);
        await using var sut = new LimitedHashingStream(head, new MemoryStream(rest), maxBytes: 40);
        using var copy = new MemoryStream();

        await sut.CopyToAsync(copy, Ct);

        copy.ToArray().ShouldBe([.. head, .. rest]);
        sut.BytesRead.ShouldBe(40);
        sut.ChecksumHex().ShouldBe(Convert.ToHexStringLower(SHA256.HashData([.. head, .. rest])));
    }

    [Fact]
    public async Task The_head_counts_towards_the_cap()
    {
        await using var sut = new LimitedHashingStream(RandomBytes(10), new MemoryStream(RandomBytes(30)), maxBytes: 39);

        await Should.ThrowAsync<UploadTooLargeException>(() => sut.CopyToAsync(Stream.Null, Ct));
    }

    [Fact]
    public void The_stream_is_forward_only_and_read_only()
    {
        using var sut = new LimitedHashingStream(new MemoryStream(RandomBytes(10)), maxBytes: 10);

        sut.CanRead.ShouldBeTrue();
        sut.CanSeek.ShouldBeFalse();
        sut.CanWrite.ShouldBeFalse();
        Should.Throw<NotSupportedException>(() => sut.Length);
        Should.Throw<NotSupportedException>(() => sut.Position);
        Should.Throw<NotSupportedException>(() => sut.Position = 0);
        Should.Throw<NotSupportedException>(() => sut.Seek(0, SeekOrigin.Begin));
        Should.Throw<NotSupportedException>(() => sut.SetLength(1));
        Should.Throw<NotSupportedException>(() => sut.Write([1], 0, 1));
    }

    [Fact]
    public void Disposing_leaves_the_inner_stream_open()
    {
        var inner = new MemoryStream(RandomBytes(10));
        var sut = new LimitedHashingStream(inner, maxBytes: 10);

        sut.Dispose();

        inner.CanRead.ShouldBeTrue();
    }

    [Fact]
    public void A_negative_cap_is_refused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new LimitedHashingStream(new MemoryStream(), maxBytes: -1));
    }

    private static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        new Random(count).NextBytes(bytes);
        return bytes;
    }

    /// <summary>Hands out at most <c>chunk</c> bytes per read, as a network stream may.</summary>
    private sealed class TrickleStream(byte[] content, int chunk) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var take = Math.Min(Math.Min(count, chunk), content.Length - _position);
            Array.Copy(content, _position, buffer, offset, take);
            _position += take;
            return take;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Claims a small length but delivers everything it holds.</summary>
    private sealed class LyingLengthStream(byte[] content, long declaredLength) : MemoryStream(content)
    {
        public override long Length => declaredLength;
    }

    /// <summary>Never ends; counts what it delivered.</summary>
    private sealed class EndlessStream : Stream
    {
        public long Delivered { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'x', offset, count);
            Delivered += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
