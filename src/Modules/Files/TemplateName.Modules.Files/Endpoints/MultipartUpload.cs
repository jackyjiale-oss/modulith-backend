using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.SharedKernel;

namespace TemplateName.Modules.Files.Endpoints;

/// <summary>The file part of an upload, not yet read.</summary>
/// <param name="Content">The part's body, streamed from the request; read it once, forward only, before reading anything else of the request.</param>
/// <param name="FileName">The name from the part's <c>Content-Disposition</c> (<c>filename*</c> before <c>filename</c>); for display only.</param>
/// <param name="ContentType">The part's <c>Content-Type</c>, as the client sent it; never trusted.</param>
internal sealed record MultipartFile(Stream Content, string FileName, string? ContentType);

/// <summary>
/// Finds the file part of a <c>multipart/form-data</c> upload by reading the request body with <see cref="MultipartReader"/>, so the file
/// is streamed and never buffered; <c>Request.Form</c> and <c>IFormFile</c> are never used, because they buffer the whole body first.
/// </summary>
internal static class MultipartUpload
{
    /// <summary>The longest boundary RFC 2046 allows.</summary>
    internal const int MaxBoundaryLength = 128;

    /// <summary>The largest text field that may come before the file part; it is read and thrown away.</summary>
    internal const int MaxFieldBytes = 8 * 1024;

    private const string FormData = "multipart/form-data";
    private const string FormDataDisposition = "form-data";

    /// <summary>
    /// Reads the body up to the start of the first file part and returns that part, its body unread. A text field before it is skipped
    /// (at most <see cref="MaxFieldBytes"/>); anything after it is never read, so a second file part is ignored. Fails with
    /// <see cref="FileErrors.MalformedUpload"/> when the request is not <c>multipart/form-data</c> with a boundary of at most
    /// <see cref="MaxBoundaryLength"/> characters, a part has no <c>form-data</c> disposition, a field is too long, the file part has no
    /// file name, the body is not valid multipart, or there is no file part.
    /// </summary>
    public static async Task<Result<MultipartFile>> ReadSingleFileAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var boundary = BoundaryOf(request.ContentType);
        if (boundary is null)
        {
            return FileErrors.MalformedUpload;
        }

        var reader = new MultipartReader(boundary, request.Body);
        try
        {
            while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                    || !disposition.DispositionType.Equals(FormDataDisposition, StringComparison.OrdinalIgnoreCase))
                {
                    return FileErrors.MalformedUpload;
                }

                if (!disposition.IsFileDisposition())
                {
                    if (!await SkipFieldAsync(section.Body, cancellationToken))
                    {
                        return FileErrors.MalformedUpload;
                    }

                    continue;
                }

                var fileName = FileNameOf(disposition);
                return fileName is null
                    ? FileErrors.MalformedUpload
                    : new MultipartFile(new MalformedMultipartStream(section.Body), fileName, section.ContentType);
            }
        }
        catch (Exception exception) when (MalformedMultipartStream.IsMalformed(exception))
        {
            // MultipartReader's verdict on a body that is not valid multipart: headers too long, a part cut off before its boundary.
            return FileErrors.MalformedUpload;
        }

        return FileErrors.MalformedUpload;
    }

    /// <summary>The unquoted boundary of a <c>multipart/form-data</c> content type; <see langword="null"/> when there is none or it is too long.</summary>
    private static string? BoundaryOf(string? contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
            || !mediaType.MediaType.Equals(FormData, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary);
        return StringSegment.IsNullOrEmpty(boundary) || boundary.Length > MaxBoundaryLength ? null : boundary.ToString();
    }

    /// <summary><c>filename*</c> (RFC 5987, decoded by the parser) before <c>filename</c>; <see langword="null"/> when both are blank.</summary>
    private static string? FileNameOf(ContentDispositionHeaderValue disposition)
    {
        foreach (var candidate in new[] { disposition.FileNameStar, disposition.FileName })
        {
            var name = HeaderUtilities.RemoveQuotes(candidate).ToString();
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>Reads a text field to its end into a fixed buffer; <see langword="false"/> when it holds more than <see cref="MaxFieldBytes"/>.</summary>
    private static async Task<bool> SkipFieldAsync(Stream body, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxFieldBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await body.ReadAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0)
            {
                return true;
            }

            total += read;
        }

        return false;
    }

    /// <summary>
    /// The file part's body, unchanged except that the plain <see cref="IOException"/> the multipart reader throws when the body ends
    /// before the part's closing boundary becomes an <see cref="InvalidDataException"/>, so the endpoint can answer it as a malformed upload
    /// without mistaking a storage failure (another kind of <see cref="IOException"/>, never from this stream) for the client's fault.
    /// </summary>
    private sealed class MalformedMultipartStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <summary>
        /// Whether <paramref name="exception"/> is how the multipart reader reports a malformed body: <see cref="InvalidDataException"/>,
        /// or exactly <see cref="IOException"/> (a client that went away, or Kestrel's body limit, throws a subclass, which is not malformed).
        /// </summary>
        internal static bool IsMalformed(Exception exception) =>
            exception is InvalidDataException || exception.GetType() == typeof(IOException);

        public override int Read(byte[] buffer, int offset, int count)
        {
            try
            {
                return inner.Read(buffer, offset, count);
            }
            catch (Exception exception) when (IsMalformed(exception))
            {
                throw Malformed(exception);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await inner.ReadAsync(buffer, cancellationToken);
            }
            catch (Exception exception) when (IsMalformed(exception))
            {
                throw Malformed(exception);
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private static InvalidDataException Malformed(Exception exception) =>
            exception as InvalidDataException ?? new InvalidDataException("The file part ends before its closing boundary.", exception);
    }
}
