using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using TemplateName.Infrastructure.Common.Outbox;
using TemplateName.IntegrationTests.Infrastructure;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Infrastructure.Persistence;

namespace TemplateName.IntegrationTests.Files;

/// <summary>
/// An upload end to end through processing: <c>POST /api/v1/files</c> saves the row as <c>Scanning</c>, and the Files outbox (run by hand,
/// as <c>Outbox:Enabled</c> is off in tests) scans it, re-encodes an image and writes its thumbnail.
/// </summary>
public sealed class ProcessingTests(IntegrationTestWebAppFactory factory) : IntegrationTestBase(factory)
{
    private const string Route = "/api/v1/files";
    private const string ExifMarker = "PROCESSING-TESTS-CAMERA";

    private static readonly byte[] Pdf = "%PDF-1.4\n1 0 obj << /Type /Catalog >> endobj\ntrailer << /Root 1 0 R >>\n%%EOF\n"u8.ToArray();

    [Fact]
    public async Task Uploaded_jpeg_is_reencoded_without_exif_and_gets_a_thumbnail()
    {
        await SignInAsync();
        var jpeg = WithExif(Jpeg(640, 480));
        Contains(jpeg, "Exif\0\0"u8).ShouldBeTrue();

        var id = await UploadAsync(jpeg, "photo.jpg", "image/jpeg");
        await DispatchFilesOutboxAsync();

        var file = await FindAsync(id);
        file.Status.ShouldBe(FileStatus.Available);
        file.Width.ShouldBe(640);
        file.Height.ShouldBe(480);

        var stored = await File.ReadAllBytesAsync(Path.Combine(Factory.FilesRootPath, file.StorageKey), Ct);
        Contains(stored, "Exif\0\0"u8).ShouldBeFalse();
        Contains(stored, Encoding.ASCII.GetBytes(ExifMarker)).ShouldBeFalse();
        file.SizeBytes.ShouldBe(stored.Length);
        file.ChecksumSha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(stored)));

        file.ThumbnailStorageKey.ShouldNotBeNull();
        var thumbnail = await File.ReadAllBytesAsync(Path.Combine(Factory.FilesRootPath, file.ThumbnailStorageKey), Ct);
        using var codec = SKCodec.Create(new MemoryStream(thumbnail));
        codec.EncodedFormat.ShouldBe(SKEncodedImageFormat.Webp);
        Math.Max(codec.Info.Width, codec.Info.Height).ShouldBe(320);
    }

    [Fact]
    public async Task Uploaded_pdf_becomes_available_untouched()
    {
        await SignInAsync();

        var id = await UploadAsync(Pdf, "report.pdf", "application/pdf");
        await DispatchFilesOutboxAsync();

        var file = await FindAsync(id);
        file.Status.ShouldBe(FileStatus.Available);
        file.SizeBytes.ShouldBe(Pdf.Length);
        file.ChecksumSha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(Pdf)));
        file.ThumbnailStorageKey.ShouldBeNull();
        file.Width.ShouldBeNull();
        (await File.ReadAllBytesAsync(Path.Combine(Factory.FilesRootPath, file.StorageKey), Ct)).ShouldBe(Pdf);
    }

    private async Task<Guid> UploadAsync(byte[] bytes, string fileName, string contentType)
    {
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var content = new MultipartFormDataContent { { part, "file", fileName } };
        using var response = await Client.PostAsync(Route, content, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return body.GetProperty("id").GetGuid();
    }

    /// <summary>Runs the Files outbox dispatcher until it finds nothing due.</summary>
    private async Task DispatchFilesOutboxAsync()
    {
        const int MaxRounds = 100;
        var dispatcher = Factory.Services.GetRequiredService<OutboxDispatcher<FilesDbContext>>();
        for (var round = 0; round < MaxRounds; round++)
        {
            if (await dispatcher.ProcessBatchAsync(Ct) == 0)
            {
                return;
            }
        }

        throw new InvalidOperationException($"The Files outbox was still being dispatched after {MaxRounds} rounds.");
    }

    private async Task<FileObject> FindAsync(Guid id)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var file = await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Set<FileObject>().AsNoTracking()
            .SingleOrDefaultAsync(file => file.Id == id, Ct);
        return file.ShouldNotBeNull();
    }

    private static bool Contains(byte[] haystack, ReadOnlySpan<byte> needle) => haystack.AsSpan().IndexOf(needle) >= 0;

    private static byte[] Jpeg(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.SteelBlue);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    /// <summary><paramref name="jpeg"/> with an APP1 Exif segment (one Make tag of <see cref="ExifMarker"/>) right after the SOI marker.</summary>
    private static byte[] WithExif(byte[] jpeg)
    {
        var make = Encoding.ASCII.GetBytes(ExifMarker + "\0");
        var tiff = new byte[26 + make.Length];
        "II"u8.CopyTo(tiff);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(10), 0x010F); // Make
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(12), 2); // ASCII
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(14), (uint)make.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(18), 26);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(22), 0);
        make.CopyTo(tiff, 26);

        byte[] exifHeader = [.. "Exif"u8, 0, 0];
        var length = 2 + exifHeader.Length + tiff.Length;
        return [.. jpeg.AsSpan(0, 2), 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. exifHeader, .. tiff, .. jpeg.AsSpan(2)];
    }
}
