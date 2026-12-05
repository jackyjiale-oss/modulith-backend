using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using TemplateName.Modules.Files.Application.Files.Content;
using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Endpoints;

/// <summary>
/// How a stored file goes back to its owner: the detected type, <c>nosniff</c>, a private cache that revalidates by entity tag, Range
/// support, and a <c>Content-Disposition</c> that is <c>attachment</c> unless the caller asked for <c>inline</c> on a type a browser
/// renders without running it.
/// </summary>
internal static class FileDownloads
{
    /// <summary>The cache policy of every download: only the user's own cache, and only after checking the entity tag.</summary>
    internal const string CacheControl = "private, no-cache";

    private const string PdfContentType = "application/pdf";

    /// <summary>
    /// Whether a file may be served <c>inline</c>: every image and video, and a document only when it is a PDF. Other documents (text,
    /// CSV, Office files) are always attachments, so a browser never renders them as a page of the API's origin.
    /// </summary>
    internal static bool MayBeShownInline(FileKind kind, string contentType) => kind switch
    {
        FileKind.Image or FileKind.Video => true,
        FileKind.Document => string.Equals(contentType, PdfContentType, StringComparison.Ordinal),
        _ => false,
    };

    /// <summary>
    /// The <c>Content-Disposition</c> value for <paramref name="fileName"/>: <c>filename*</c> carries the name exactly (RFC 5987, UTF-8 and
    /// percent-encoded), and <c>filename</c> an ASCII fallback for old clients in which every character outside printable ASCII, every quote
    /// and every backslash is <c>_</c> (RFC 6266). The value is printable ASCII only, so no name can end the header or start another.
    /// </summary>
    internal static string ContentDisposition(string fileName, bool inline)
    {
        ArgumentNullException.ThrowIfNull(fileName);

        var header = new ContentDispositionHeaderValue(inline ? "inline" : "attachment");
        header.SetHttpFileName(fileName);
        header.FileName = HeaderUtilities.EscapeAsQuotedString(AsciiFallback(fileName));
        return header.ToString();
    }

    /// <summary>
    /// Writes the download headers on <paramref name="response"/> and returns the result that streams <paramref name="file"/>. The result
    /// answers a single byte <c>Range</c> with 206, one past the end with 416, a matching <c>If-None-Match</c> with 304, and anything else (a
    /// malformed range, several ranges or another unit) with the whole file; it disposes the stream whatever it answers.
    /// </summary>
    internal static IResult Serve(HttpResponse response, FileContent file, bool inline, string entityTag)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(file);

        // The host's security headers add nosniff too; it is set here as well so a download never depends on that middleware.
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = CacheControl;
        response.Headers.ContentDisposition = ContentDisposition(file.FileName, inline);

        // ASP.NET Core's range processing reads any unit as bytes; a range in another unit is ignored instead (RFC 9110 Section 14.2).
        var request = response.HttpContext.Request;
        if (RangeHeaderValue.TryParse(request.Headers.Range.ToString(), out var range)
            && !string.Equals(range.Unit.Value, "bytes", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.Remove(HeaderNames.Range);
        }

        return Results.File(
            file.Content,
            file.ContentType,
            fileDownloadName: null,
            lastModified: null,
            entityTag: new EntityTagHeaderValue($"\"{entityTag}\""),
            enableRangeProcessing: true);
    }

    private static string AsciiFallback(string fileName)
    {
        var fallback = new StringBuilder(fileName.Length);
        foreach (var character in fileName)
        {
            fallback.Append(character is >= ' ' and <= '~' and not '"' and not '\\' ? character : '_');
        }

        return fallback.ToString();
    }
}
