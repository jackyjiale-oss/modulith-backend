using System.Buffers;
using System.Text;

namespace TemplateName.Modules.Files.Application.Inspection;

/// <summary>What <see cref="FileTypeSniffer"/> found in the first bytes of a file.</summary>
/// <param name="Recognised">Whether the bytes match a signature this module knows, or are printable UTF-8 text.</param>
/// <param name="ContentType">The canonical media type of the family, empty when not recognised.</param>
/// <param name="Family">One of <c>jpeg</c>, <c>png</c>, <c>webp</c>, <c>gif</c>, <c>pdf</c>, <c>zip</c>, <c>mp4</c>, <c>webm</c>, <c>text</c>; empty when not recognised.</param>
internal sealed record SniffResult(bool Recognised, string ContentType, string Family)
{
    /// <summary>The result for bytes that match nothing.</summary>
    public static SniffResult Unrecognised { get; } = new(false, string.Empty, string.Empty);
}

/// <summary>
/// Names the type of a file from its first bytes alone, never from what the client claims. It reads only the head, so it proves that the
/// file <em>starts</em> like that type, not that the rest is sound: a PNG followed by a script is a PNG here, and the later image re-encode
/// is what removes the script. Office files are zip containers, so for them the sniff proves only <c>zip</c>.
/// </summary>
internal static class FileTypeSniffer
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] Gif87 = "GIF87a"u8.ToArray();
    private static readonly byte[] Gif89 = "GIF89a"u8.ToArray();
    private static readonly byte[] Riff = "RIFF"u8.ToArray();
    private static readonly byte[] Webp = "WEBP"u8.ToArray();
    private static readonly byte[] Pdf = "%PDF-"u8.ToArray();
    private static readonly byte[] Zip = [(byte)'P', (byte)'K', 0x03, 0x04];
    private static readonly byte[] Ftyp = "ftyp"u8.ToArray();
    private static readonly byte[] Ebml = [0x1A, 0x45, 0xDF, 0xA3];
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>Detects the family of <paramref name="head"/>, the first bytes of the file (a few hundred are enough).</summary>
    public static SniffResult Detect(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(Jpeg))
        {
            return new SniffResult(true, "image/jpeg", "jpeg");
        }

        if (head.StartsWith(Png))
        {
            return new SniffResult(true, "image/png", "png");
        }

        if (head.StartsWith(Gif87) || head.StartsWith(Gif89))
        {
            return new SniffResult(true, "image/gif", "gif");
        }

        if (head.Length >= 12 && head[..4].SequenceEqual(Riff) && head.Slice(8, 4).SequenceEqual(Webp))
        {
            return new SniffResult(true, "image/webp", "webp");
        }

        if (head.StartsWith(Pdf))
        {
            return new SniffResult(true, "application/pdf", "pdf");
        }

        if (head.StartsWith(Zip))
        {
            return new SniffResult(true, "application/zip", "zip");
        }

        if (head.Length >= 8 && head.Slice(4, 4).SequenceEqual(Ftyp))
        {
            return new SniffResult(true, "video/mp4", "mp4");
        }

        if (head.StartsWith(Ebml))
        {
            return new SniffResult(true, "video/webm", "webm");
        }

        return IsPrintableUtf8(head) ? new SniffResult(true, "text/plain", "text") : SniffResult.Unrecognised;
    }

    /// <summary>
    /// Text is valid UTF-8 (a byte order mark is allowed, and a character cut off by the end of the head is not an error) with no NUL and no
    /// control character other than tab, line feed, form feed and carriage return. Anything binary has a NUL or a control byte within its
    /// first bytes, and UTF-16 text has NULs, so neither passes.
    /// </summary>
    private static bool IsPrintableUtf8(ReadOnlySpan<byte> head)
    {
        var rest = head.StartsWith(Utf8Bom) ? head[Utf8Bom.Length..] : head;
        if (rest.IsEmpty)
        {
            return false;
        }

        while (!rest.IsEmpty)
        {
            var status = Rune.DecodeFromUtf8(rest, out var rune, out var consumed);
            if (status == OperationStatus.NeedMoreData)
            {
                return true;
            }

            if (status != OperationStatus.Done || IsDisallowedControl(rune))
            {
                return false;
            }

            rest = rest[consumed..];
        }

        return true;
    }

    private static bool IsDisallowedControl(Rune rune) =>
        Rune.IsControl(rune) && rune.Value is not (0x09 or 0x0A or 0x0C or 0x0D);
}
