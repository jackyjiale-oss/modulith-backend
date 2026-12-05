using System.Diagnostics;
using Microsoft.Extensions.Options;
using SkiaSharp;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Processing;
using TemplateName.Modules.Files.Infrastructure.Processing;

namespace TemplateName.UnitTests.Files.Processing;

/// <summary>The SkiaSharp image processor, run for real against images built at test time.</summary>
public sealed class ImageProcessorTests
{
    private const int ThumbnailLongEdge = 64;

    private readonly ImageProcessor _sut = new(Options.Create(new FilesOptions
    {
        Images = new ImageOptions { MaxPixels = 4_000_000, ThumbnailLongEdge = ThumbnailLongEdge },
    }));

    /// <summary>A quarter of an image, where the orientation test looks for the red block.</summary>
    public enum Quadrant
    {
        TopLeft,
        TopRight,
        BottomRight,
        BottomLeft,
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Thumbnails_are_webp()
    {
        _sut.ThumbnailContentType.ShouldBe("image/webp");
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg, "image/jpeg")]
    [InlineData(SKEncodedImageFormat.Png, "image/png")]
    [InlineData(SKEncodedImageFormat.Webp, "image/webp")]
    public async Task Each_format_is_reencoded_in_its_own_format(SKEncodedImageFormat format, string contentType)
    {
        var source = ImageFixtures.Encode(format, 200, 100);

        var result = await ReencodeAsync(source, contentType);

        result.Width.ShouldBe(200);
        result.Height.ShouldBe(100);
        using var codec = SKCodec.Create(new MemoryStream(ReadAll(result.Reencoded)));
        codec.EncodedFormat.ShouldBe(format);
        codec.Info.Width.ShouldBe(200);
    }

    [Fact]
    public async Task Exif_is_dropped_from_a_jpeg()
    {
        var source = ImageFixtures.WithExif(ImageFixtures.Jpeg(200, 100), orientation: 1);
        ImageFixtures.HasApp1(source).ShouldBeTrue();

        var result = await ReencodeAsync(source, "image/jpeg");

        var bytes = ReadAll(result.Reencoded);
        ImageFixtures.HasApp1(bytes).ShouldBeFalse();
        ImageFixtures.Contains(bytes, "Exif\0\0"u8).ShouldBeFalse();
        ImageFixtures.Contains(bytes, System.Text.Encoding.ASCII.GetBytes(ImageFixtures.ExifMarker)).ShouldBeFalse();
    }

    [Fact]
    public async Task Orientation_six_rotates_the_pixels_clockwise()
    {
        // 200x100 with red in the top-left quarter; orientation 6 says "rotate 90 degrees clockwise to display".
        var source = ImageFixtures.WithExif(ImageFixtures.Jpeg(200, 100), orientation: 6);

        var result = await ReencodeAsync(source, "image/jpeg");

        result.Width.ShouldBe(100);
        result.Height.ShouldBe(200);
        var bytes = ReadAll(result.Reencoded);
        ImageFixtures.HasApp1(bytes).ShouldBeFalse();
        using var codec = SKCodec.Create(new MemoryStream(bytes));
        codec.EncodedOrigin.ShouldBe(SKEncodedOrigin.TopLeft);
        using var bitmap = SKBitmap.Decode(bytes);
        bitmap.Width.ShouldBe(100);
        bitmap.Height.ShouldBe(200);

        // Turned clockwise, the red top-left quarter is now the top-right one.
        IsRed(bitmap.GetPixel(75, 25)).ShouldBeTrue();
        IsRed(bitmap.GetPixel(25, 25)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(1, false, Quadrant.TopLeft)]
    [InlineData(2, false, Quadrant.TopRight)] // mirrored left to right
    [InlineData(3, false, Quadrant.BottomRight)] // turned 180 degrees
    [InlineData(4, false, Quadrant.BottomLeft)] // mirrored top to bottom
    [InlineData(5, true, Quadrant.TopLeft)] // transposed
    [InlineData(6, true, Quadrant.TopRight)] // turned 90 degrees clockwise
    [InlineData(7, true, Quadrant.BottomRight)] // transversed
    [InlineData(8, true, Quadrant.BottomLeft)] // turned 90 degrees counterclockwise
    public async Task Every_exif_orientation_is_applied_to_the_pixels(int orientation, bool swapsDimensions, Quadrant red)
    {
        // 200x100 with red in the top-left quarter: once the orientation is applied, the red quarter is where a viewer shows it.
        var source = ImageFixtures.WithExif(ImageFixtures.Jpeg(200, 100), orientation: (ushort)orientation);

        var result = await ReencodeAsync(source, "image/jpeg");

        var (width, height) = swapsDimensions ? (100, 200) : (200, 100);
        result.Width.ShouldBe(width);
        result.Height.ShouldBe(height);
        var bytes = ReadAll(result.Reencoded);
        using (var codec = SKCodec.Create(new MemoryStream(bytes)))
        {
            codec.EncodedOrigin.ShouldBe(SKEncodedOrigin.TopLeft);
        }

        using var bitmap = SKBitmap.Decode(bytes);
        bitmap.Width.ShouldBe(width);
        bitmap.Height.ShouldBe(height);
        foreach (var quadrant in Enum.GetValues<Quadrant>())
        {
            var x = quadrant is Quadrant.TopLeft or Quadrant.BottomLeft ? width / 4 : width * 3 / 4;
            var y = quadrant is Quadrant.TopLeft or Quadrant.TopRight ? height / 4 : height * 3 / 4;
            IsRed(bitmap.GetPixel(x, y)).ShouldBe(quadrant == red, $"orientation {orientation}, the {quadrant} quarter");
        }
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Png, "image/png", 2)]
    [InlineData(SKEncodedImageFormat.Jpeg, "image/jpeg", 6)]
    [InlineData(SKEncodedImageFormat.Webp, "image/webp", 6)]
    public async Task Wide_gamut_pixels_are_converted_to_srgb_before_the_profile_is_dropped(
        SKEncodedImageFormat format, string contentType, int tolerance)
    {
        // A saturated orange stored as Display P3 values; read as sRGB without conversion, it would look duller.
        var raw = new SKColor(200, 100, 50);
        var source = ImageFixtures.Solid(format, raw, ImageFixtures.DisplayP3());
        ImageFixtures.HasIccProfile(source).ShouldBeTrue();
        var expected = ImageFixtures.PixelInSrgb(source);
        Distance(expected, raw).ShouldBeGreaterThan(3 * tolerance, "the fixture must make the conversion visible");

        var result = await ReencodeAsync(source, contentType);

        var output = ReadAll(result.Reencoded);
        ImageFixtures.HasApp1(output).ShouldBeFalse();
        using (var codec = SKCodec.Create(new MemoryStream(output)))
        {
            // No profile, or an sRGB one; either way a viewer reads the pixels as sRGB.
            (codec.Info.ColorSpace is null || codec.Info.ColorSpace.IsSrgb).ShouldBeTrue();
        }

        using var decoded = SKBitmap.Decode(output);
        var actual = decoded.GetPixel(decoded.Width / 2, decoded.Height / 2);
        Distance(actual, expected).ShouldBeLessThanOrEqualTo(tolerance);
        Distance(actual, raw).ShouldBeGreaterThan(tolerance);

        using var thumbnail = SKBitmap.Decode(ReadAll(result.Thumbnail));
        Distance(thumbnail.GetPixel(0, 0), expected).ShouldBeLessThanOrEqualTo(tolerance);
    }

    [Fact]
    public async Task Over_pixel_cap_returns_null_from_the_header()
    {
        // 100000 x 100000 claimed, with no pixel data: decoding would need 40 GB.
        var source = ImageFixtures.PngHeaderOnly(100_000, 100_000);
        var stopwatch = Stopwatch.StartNew();

        var result = await _sut.ReencodeAsync(new MemoryStream(source), "image/png", Ct);

        stopwatch.Stop();
        result.ShouldBeNull();
        stopwatch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Corrupt_image_throws_an_image_processing_exception()
    {
        await Should.ThrowAsync<ImageProcessingException>(
            () => _sut.ReencodeAsync(new MemoryStream(ImageFixtures.CorruptJpeg()), "image/jpeg", Ct));
    }

    [Fact]
    public async Task Thumbnail_is_webp_on_the_long_edge_preserving_the_aspect_ratio()
    {
        var result = await ReencodeAsync(ImageFixtures.Png(400, 100), "image/png");

        var thumbnail = ReadAll(result.Thumbnail);
        using var codec = SKCodec.Create(new MemoryStream(thumbnail));
        codec.EncodedFormat.ShouldBe(SKEncodedImageFormat.Webp);
        codec.Info.Width.ShouldBe(ThumbnailLongEdge);
        codec.Info.Height.ShouldBe(ThumbnailLongEdge / 4);
    }

    [Fact]
    public async Task Thumbnail_never_upscales()
    {
        var result = await ReencodeAsync(ImageFixtures.Png(40, 20), "image/png");

        using var codec = SKCodec.Create(new MemoryStream(ReadAll(result.Thumbnail)));
        codec.Info.Width.ShouldBe(40);
        codec.Info.Height.ShouldBe(20);
    }

    [Fact]
    public async Task A_trailing_payload_after_the_image_is_dropped()
    {
        var source = ImageFixtures.WithTrailingPayload(ImageFixtures.Png(50, 50));

        var result = await ReencodeAsync(source, "image/png");

        ImageFixtures.Contains(ReadAll(result.Reencoded), System.Text.Encoding.ASCII.GetBytes(ImageFixtures.TrailingPayload))
            .ShouldBeFalse();
    }

    [Fact]
    public async Task Gif_is_returned_unchanged_with_a_webp_thumbnail()
    {
        var result = await ReencodeAsync(ImageFixtures.Gif, "image/gif");

        ReadAll(result.Reencoded).ShouldBe(ImageFixtures.Gif);
        result.Width.ShouldBe(1);
        result.Height.ShouldBe(1);
        using var codec = SKCodec.Create(new MemoryStream(ReadAll(result.Thumbnail)));
        codec.EncodedFormat.ShouldBe(SKEncodedImageFormat.Webp);
    }

    [Fact]
    public async Task A_type_that_is_not_an_image_is_refused()
    {
        await Should.ThrowAsync<ImageProcessingException>(
            () => _sut.ReencodeAsync(new MemoryStream(ImageFixtures.Png(10, 10)), "application/pdf", Ct));
    }

    private static bool IsRed(SKColor color) => color.Red > 200 && color.Blue < 60;

    /// <summary>The largest difference between the two colours in any channel.</summary>
    private static int Distance(SKColor a, SKColor b)
        => Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue)));

    private static byte[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private async Task<ImageResult> ReencodeAsync(byte[] source, string contentType)
    {
        var result = await _sut.ReencodeAsync(new MemoryStream(source), contentType, Ct);
        result.ShouldNotBeNull();
        return result;
    }
}
