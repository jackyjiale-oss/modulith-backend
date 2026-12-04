using Microsoft.Extensions.Options;
using SkiaSharp;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Processing;

namespace TemplateName.Modules.Files.Infrastructure.Processing;

/// <summary>
/// The SkiaSharp <see cref="IImageProcessor"/> (ADR 0044). The upload, at most <c>Files:Kinds:Image:MaxBytes</c>, is read into memory;
/// the codec reads the dimensions from the header and an image over <c>Files:Images:MaxPixels</c> is refused before a pixel is decoded,
/// which also bounds the decode's memory (four bytes a pixel, twice over when the orientation needs a rotated copy). JPEG, PNG and WebP
/// are decoded into sRGB (converted from any embedded profile) with <see cref="SKCodec.EncodedOrigin"/> applied (Skia does not apply it,
/// so a phone photo would otherwise come out sideways) and encoded afresh in their own format: JPEG and WebP at quality 90, PNG lossless.
/// Nothing of the original survives but the pixels: no EXIF (location, camera), XMP, original ICC profile, comment or bytes after the
/// image's end (the JPEG and WebP encoders write an sRGB profile of their own). A GIF is not re-encoded, because Skia
/// cannot encode GIF and a change of type would break animation: its first frame is decoded, to prove it is an image and to make the
/// thumbnail, and the bytes are kept as uploaded, metadata and trailing data included. Every thumbnail is a WebP (which keeps
/// transparency) at most <c>Files:Images:ThumbnailLongEdge</c> on its longer side, never larger than the image.
/// </summary>
internal sealed class ImageProcessor(IOptions<FilesOptions> options) : IImageProcessor
{
    private const int Quality = 90;
    private const int ThumbnailQuality = 80;

    // Skia's shared sRGB instance; every decode targets it.
    private static readonly SKColorSpace Srgb = SKColorSpace.CreateSrgb();

    public string ThumbnailContentType => "image/webp";

    public async Task<ImageResult?> ReencodeAsync(Stream source, string sniffedContentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var format = FormatOf(sniffedContentType);

        byte[] bytes;
        using (var buffer = new MemoryStream())
        {
            await source.CopyToAsync(buffer, cancellationToken);
            bytes = buffer.ToArray();
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Process(bytes, format, options.Value.Images);
    }

    private static ImageResult? Process(byte[] bytes, SKEncodedImageFormat format, ImageOptions limits)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data)
            ?? throw new ImageProcessingException("The bytes are not an image the decoder recognises.");

        if (codec.EncodedFormat != format)
        {
            throw new ImageProcessingException($"The bytes decode as {codec.EncodedFormat}, not {format}.");
        }

        // The header's claim, checked before any pixel is decoded.
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > limits.MaxPixels)
        {
            return null;
        }

        using var decoded = Decode(codec);

        // A GIF carries no orientation; for the others, the pixels are turned the way the EXIF says before anything is encoded.
        using var oriented = format == SKEncodedImageFormat.Gif ? null : Orient(decoded, codec.EncodedOrigin);
        var image = oriented ?? decoded;

        var reencoded = format == SKEncodedImageFormat.Gif
            ? new MemoryStream(bytes, writable: false)
            : Encode(image, format, format == SKEncodedImageFormat.Png ? 100 : Quality);
        try
        {
            var thumbnail = Thumbnail(image, limits.ThumbnailLongEdge);
            return new ImageResult(reencoded, thumbnail, image.Width, image.Height);
        }
        catch
        {
            reencoded.Dispose();
            throw;
        }
    }

    private static SKEncodedImageFormat FormatOf(string sniffedContentType) => sniffedContentType switch
    {
        "image/jpeg" => SKEncodedImageFormat.Jpeg,
        "image/png" => SKEncodedImageFormat.Png,
        "image/webp" => SKEncodedImageFormat.Webp,
        "image/gif" => SKEncodedImageFormat.Gif,
        _ => throw new ImageProcessingException($"'{sniffedContentType}' is not an image type this processor handles."),
    };

    /// <summary>
    /// Decodes the whole image (the first frame of an animation) into sRGB; anything short of a complete decode is refused. The
    /// destination colour space makes the codec convert from the image's embedded profile (Display P3 from a phone, Adobe RGB from a
    /// camera), so the colours stay right once the profile is dropped and a viewer reads the pixels as sRGB.
    /// </summary>
    private static SKBitmap Decode(SKCodec codec)
    {
        var info = new SKImageInfo(
            codec.Info.Width,
            codec.Info.Height,
            SKColorType.Rgba8888,
            codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul,
            Srgb);
        var bitmap = new SKBitmap();
        try
        {
            if (!bitmap.TryAllocPixels(info))
            {
                throw new InvalidOperationException($"Could not allocate {info.Width}x{info.Height} pixels to decode an image.");
            }

            var result = codec.GetPixels(info, bitmap.GetPixels());
            if (result != SKCodecResult.Success)
            {
                throw new ImageProcessingException($"The image did not decode: {result}.");
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>
    /// A copy of <paramref name="bitmap"/> turned as <paramref name="origin"/> says it is to be displayed, or <see langword="null"/> when it
    /// is already upright. The matrices map a source pixel (x, y) of a w by h image to where it is displayed.
    /// </summary>
    private static SKBitmap? Orient(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        float w = bitmap.Width;
        float h = bitmap.Height;
        var (matrix, swap) = origin switch
        {
            SKEncodedOrigin.TopRight => (new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1), false), // mirrored horizontally
            SKEncodedOrigin.BottomRight => (new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1), false), // turned 180 degrees
            SKEncodedOrigin.BottomLeft => (new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1), false), // mirrored vertically
            SKEncodedOrigin.LeftTop => (new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1), true), // transposed
            SKEncodedOrigin.RightTop => (new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1), true), // turned 90 degrees clockwise
            SKEncodedOrigin.RightBottom => (new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1), true), // transversed
            SKEncodedOrigin.LeftBottom => (new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1), true), // turned 90 degrees anticlockwise
            _ => (SKMatrix.Identity, false),
        };
        if (matrix == SKMatrix.Identity)
        {
            return null;
        }

        var info = bitmap.Info.WithSize(swap ? bitmap.Height : bitmap.Width, swap ? bitmap.Width : bitmap.Height);
        var turned = new SKBitmap(info);
        try
        {
            using var canvas = new SKCanvas(turned);
            canvas.SetMatrix(matrix);
            // Quarter turns and mirrors land every pixel on a pixel, so nearest sampling copies them exactly.
            canvas.DrawBitmap(bitmap, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), null);
            return turned;
        }
        catch
        {
            turned.Dispose();
            throw;
        }
    }

    private static MemoryStream Thumbnail(SKBitmap image, int longEdge)
    {
        var longest = Math.Max(image.Width, image.Height);
        if (longest <= longEdge)
        {
            return Encode(image, SKEncodedImageFormat.Webp, ThumbnailQuality);
        }

        var scale = (double)longEdge / longest;
        var size = new SKSizeI(
            Math.Max(1, (int)Math.Round(image.Width * scale)),
            Math.Max(1, (int)Math.Round(image.Height * scale)));
        using var resized = image.Resize(size, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            ?? throw new InvalidOperationException("The thumbnail could not be resized.");
        return Encode(resized, SKEncodedImageFormat.Webp, ThumbnailQuality);
    }

    private static MemoryStream Encode(SKBitmap bitmap, SKEncodedImageFormat format, int quality)
    {
        using var data = bitmap.Encode(format, quality)
            ?? throw new InvalidOperationException($"The image could not be encoded as {format}.");
        return new MemoryStream(data.ToArray(), writable: false);
    }
}
