using System.Buffers.Binary;
using System.Text;
using SkiaSharp;

namespace TemplateName.UnitTests.Files.Processing;

/// <summary>Images built at test time: real encodes from SkiaSharp, plus hand-made headers, metadata and payloads.</summary>
internal static class ImageFixtures
{
    /// <summary>The camera make written into <see cref="WithExif"/>'s metadata, so a test can look for it in the output.</summary>
    internal const string ExifMarker = "EXIF-MARKER-CAMERA";

    /// <summary>A script appended after an image's end, as a polyglot upload would carry it.</summary>
    internal const string TrailingPayload = "<script>alert('payload')</script>";

    /// <summary>A 1x1 GIF89a (one black pixel), the smallest valid GIF.</summary>
    internal static readonly byte[] Gif = Convert.FromHexString(
        "47494638396101000100800000000000FFFFFF21F90401000000002C00000000010001000002024401003B");

    /// <summary>
    /// A <paramref name="width"/> by <paramref name="height"/> image in <paramref name="format"/>: blue, with a red block in its
    /// top-left quarter so a rotation can be seen in the pixels.
    /// </summary>
    internal static byte[] Encode(SKEncodedImageFormat format, int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Blue);
            using var red = new SKPaint { Color = SKColors.Red };
            canvas.DrawRect(0, 0, width / 2f, height / 2f, red);
        }

        using var data = bitmap.Encode(format, 90);
        return data.ToArray();
    }

    internal static byte[] Jpeg(int width, int height) => Encode(SKEncodedImageFormat.Jpeg, width, height);

    internal static byte[] Png(int width, int height) => Encode(SKEncodedImageFormat.Png, width, height);

    /// <summary>Display P3 (sRGB transfer curve, P3 primaries): the space of most phone photos.</summary>
    internal static SKColorSpace DisplayP3() => SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);

    /// <summary>
    /// A <paramref name="size"/>-pixel square of <paramref name="color"/> whose pixels are in <paramref name="colorSpace"/>, encoded in
    /// <paramref name="format"/>; the encoder embeds the space as an ICC profile.
    /// </summary>
    internal static byte[] Solid(SKEncodedImageFormat format, SKColor color, SKColorSpace colorSpace, int size = 32)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Opaque, colorSpace));
        // The channel values are written as they are: Erase or a canvas would convert the (sRGB) colour into the space first.
        var pixels = bitmap.GetPixelSpan();
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = color.Red;
            pixels[offset + 1] = color.Green;
            pixels[offset + 2] = color.Blue;
            pixels[offset + 3] = 255;
        }

        using var data = bitmap.Encode(format, 100);
        return data.ToArray();
    }

    /// <summary>What Skia makes of <paramref name="encoded"/>'s pixel (0, 0) converted into sRGB: the value a correct conversion must give.</summary>
    internal static SKColor PixelInSrgb(byte[] encoded)
    {
        using var codec = SKCodec.Create(new MemoryStream(encoded));
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul, SKColorSpace.CreateSrgb());
        using var bitmap = new SKBitmap(info);
        codec.GetPixels(info, bitmap.GetPixels()).ShouldBe(SKCodecResult.Success);
        return bitmap.GetPixel(0, 0);
    }

    /// <summary>Whether <paramref name="encoded"/> carries an ICC profile: a PNG iCCP chunk, a JPEG APP2 ICC_PROFILE segment or a WebP ICCP chunk.</summary>
    internal static bool HasIccProfile(byte[] encoded)
        => Contains(encoded, "iCCP"u8) || Contains(encoded, "ICC_PROFILE"u8) || Contains(encoded, "ICCP"u8);

    /// <summary>
    /// <paramref name="jpeg"/> with a hand-built APP1 Exif segment right after the SOI marker: a Make of <see cref="ExifMarker"/>, the
    /// given orientation and a GPS IFD holding a latitude reference.
    /// </summary>
    internal static byte[] WithExif(byte[] jpeg, ushort orientation)
    {
        // TIFF (little endian): header at 0, IFD0 (3 entries) at 8, GPS IFD (1 entry) at 50, the Make string at 68.
        var make = Encoding.ASCII.GetBytes(ExifMarker + "\0");
        var tiff = new byte[68 + make.Length];
        "II"u8.CopyTo(tiff);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4), 8);

        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8), 3);
        Entry(tiff, 10, 0x010F, 2, (uint)make.Length, 68); // Make, ASCII, at 68
        Entry(tiff, 22, 0x0112, 3, 1, orientation); // Orientation, SHORT, inline
        Entry(tiff, 34, 0x8825, 4, 1, 50); // GPSInfo IFD pointer
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(46), 0);

        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(50), 1);
        Entry(tiff, 52, 0x0001, 2, 2, BinaryPrimitives.ReadUInt16LittleEndian("N\0"u8)); // GPSLatitudeRef "N", inline
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(64), 0);
        make.CopyTo(tiff, 68);

        byte[] exifHeader = [.. "Exif"u8, 0, 0];
        var segmentLength = 2 + exifHeader.Length + tiff.Length;
        byte[] app1 = [0xFF, 0xE1, (byte)(segmentLength >> 8), (byte)segmentLength, .. exifHeader, .. tiff];

        return [.. jpeg.AsSpan(0, 2), .. app1, .. jpeg.AsSpan(2)];
    }

    /// <summary>
    /// A PNG whose IHDR claims <paramref name="width"/> by <paramref name="height"/> pixels, followed by a token IDAT and IEND: the header
    /// is valid, the pixel data is not there.
    /// </summary>
    internal static byte[] PngHeaderOnly(int width, int height)
    {
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // colour type: RGB

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>A JPEG signature followed by bytes that are no image.</summary>
    internal static byte[] CorruptJpeg()
    {
        var bytes = new byte[2048];
        new Random(42).NextBytes(bytes);
        byte[] head = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, .. "JFIF"u8, 0x00];
        head.CopyTo(bytes, 0);
        return bytes;
    }

    internal static byte[] WithTrailingPayload(byte[] image) => [.. image, .. Encoding.ASCII.GetBytes(TrailingPayload)];

    internal static bool Contains(byte[] haystack, ReadOnlySpan<byte> needle) => haystack.AsSpan().IndexOf(needle) >= 0;

    /// <summary>Whether <paramref name="jpeg"/> has an APP1 marker (Exif or XMP) anywhere before its image data.</summary>
    internal static bool HasApp1(byte[] jpeg)
    {
        var position = 2;
        while (position + 4 <= jpeg.Length && jpeg[position] == 0xFF)
        {
            var marker = jpeg[position + 1];
            if (marker == 0xE1)
            {
                return true;
            }

            if (marker == 0xDA)
            {
                return false; // start of scan: no more metadata segments
            }

            position += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(position + 2));
        }

        return false;
    }

    private static void Entry(byte[] tiff, int offset, ushort tag, ushort type, uint count, uint value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(offset), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(offset + 2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(offset + 4), count);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(offset + 8), value);
    }

    private static void Chunk(Stream png, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        png.Write(length);
        byte[] typeAndData = [.. Encoding.ASCII.GetBytes(type), .. data];
        png.Write(typeAndData);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(typeAndData));
        png.Write(crc);
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
