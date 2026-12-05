using System.Security.Cryptography;

namespace TemplateName.Modules.Files.Application.Files.Upload;

/// <summary>
/// A forward-only, read-only view of an upload that counts the bytes actually received (never a declared <c>Content-Length</c>) and
/// hashes them with SHA-256 as they pass. The read that takes the count past the cap throws <see cref="UploadTooLargeException"/>, so an
/// oversize upload is refused as soon as it crosses the cap rather than after it was buffered. Disposing it leaves the inner stream open:
/// whoever opened that stream disposes it.
/// </summary>
internal sealed class LimitedHashingStream : Stream
{
    private readonly ReadOnlyMemory<byte> _head;
    private readonly Stream _rest;
    private readonly long _maxBytes;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private int _headPosition;
    private bool _disposed;

    /// <summary>Reads <paramref name="inner"/>, refusing more than <paramref name="maxBytes"/> bytes.</summary>
    public LimitedHashingStream(Stream inner, long maxBytes)
        : this(ReadOnlyMemory<byte>.Empty, inner, maxBytes)
    {
    }

    /// <summary>
    /// Reads <paramref name="head"/> (bytes already taken from the upload, such as those sniffed for its type) and then
    /// <paramref name="rest"/>, counting and hashing both as one upload of at most <paramref name="maxBytes"/> bytes.
    /// </summary>
    public LimitedHashingStream(ReadOnlyMemory<byte> head, Stream rest, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(rest);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);

        _head = head;
        _rest = rest;
        _maxBytes = maxBytes;
    }

    /// <summary>The bytes handed out so far.</summary>
    public long BytesRead { get; private set; }

    public override bool CanRead => !_disposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>The SHA-256 of the bytes read so far, as 64 lower-case hex digits; read to the end first for the checksum of the whole upload.</summary>
    public string ChecksumHex()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Convert.ToHexStringLower(_hash.GetCurrentHash());
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty)
        {
            return 0;
        }

        var read = ReadHead(buffer);
        if (read == 0)
        {
            read = _rest.Read(buffer);
        }

        return Count(buffer[..read]);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty)
        {
            return 0;
        }

        var read = ReadHead(buffer.Span);
        if (read == 0)
        {
            read = await _rest.ReadAsync(buffer, cancellationToken);
        }

        return Count(buffer.Span[..read]);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _hash.Dispose();
            _disposed = true;
        }

        base.Dispose(disposing);
    }

    private int ReadHead(Span<byte> buffer)
    {
        var remaining = _head.Length - _headPosition;
        if (remaining <= 0)
        {
            return 0;
        }

        var take = Math.Min(remaining, buffer.Length);
        _head.Span.Slice(_headPosition, take).CopyTo(buffer);
        _headPosition += take;
        return take;
    }

    private int Count(ReadOnlySpan<byte> received)
    {
        if (BytesRead + received.Length > _maxBytes)
        {
            throw new UploadTooLargeException(_maxBytes);
        }

        BytesRead += received.Length;
        _hash.AppendData(received);
        return received.Length;
    }
}
