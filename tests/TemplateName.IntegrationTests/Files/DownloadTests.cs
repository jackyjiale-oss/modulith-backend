using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TemplateName.Infrastructure.Common.Outbox;
using TemplateName.IntegrationTests.Infrastructure;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Infrastructure.Persistence;

namespace TemplateName.IntegrationTests.Files;

/// <summary>
/// The read side of the Files module: the owner's metadata, list, content and thumbnail, and the administrators' list. Rows are seeded
/// directly in the status a test needs (with their blobs in the factory's storage root); one test goes through the upload and the outbox.
/// </summary>
public sealed class DownloadTests(IntegrationTestWebAppFactory factory) : IntegrationTestBase(factory)
{
    private const string Route = "/api/v1/files";
    private const string AdminRoute = "/api/v1/admin/files";
    private const string ViewPermission = "files.files.view";
    private const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private static readonly byte[] Pdf = "%PDF-1.4\n1 0 obj << /Type /Catalog >> endobj\ntrailer << /Root 1 0 R >>\n%%EOF\n"u8.ToArray();
    private static readonly byte[] Bytes = [.. Enumerable.Range(0, 100).Select(value => (byte)value)];
    private static readonly byte[] Thumbnail = [.. "RIFF"u8, 0x10, 0, 0, 0, .. "WEBPVP8 "u8, 1, 2, 3, 4];

    [Fact]
    public async Task Owner_downloads_the_exact_bytes()
    {
        await SignInAsync();
        var id = await UploadAsync(Pdf, "report.pdf", "application/pdf");
        await DispatchFilesOutboxAsync();

        using var response = await Client.GetAsync($"{Route}/{id}/content", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Pdf);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        response.Content.Headers.ContentLength.ShouldBe(Pdf.Length);
        response.Headers.ETag!.Tag.ShouldBe($"\"{Checksum(Pdf)}\"");
        response.Headers.AcceptRanges.ShouldContain("bytes");
        response.Headers.CacheControl!.Private.ShouldBeTrue();
        response.Headers.CacheControl.NoCache.ShouldBeTrue();
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.ShouldBe("report.pdf");

        // The result executor disposed the blob's stream: nothing holds the file open any more.
        var file = await FindAsync(id);
        await ShouldBeClosedAsync(file.StorageKey);
    }

    [Fact]
    public async Task Another_user_gets_404_for_metadata_content_and_thumbnail()
    {
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId, Bytes, "photo.png", "image/png", FileKind.Image, thumbnail: Thumbnail);
        foreach (var path in Paths(file.Id))
        {
            using var own = await Client.GetAsync(path, Ct);
            own.StatusCode.ShouldBe(HttpStatusCode.OK, path);
        }

        await SignInAsync();

        foreach (var path in Paths(file.Id))
        {
            using var response = await Client.GetAsync(path, Ct);
            await ShouldBeProblemAsync(response, HttpStatusCode.NotFound, "files.not_found");
        }

        // The same answer as an id that never existed, so nothing tells the two apart.
        foreach (var path in Paths(Guid.NewGuid()))
        {
            using var response = await Client.GetAsync(path, Ct);
            await ShouldBeProblemAsync(response, HttpStatusCode.NotFound, "files.not_found");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("/00000000-0000-0000-0000-000000000001")]
    [InlineData("/00000000-0000-0000-0000-000000000001/content")]
    [InlineData("/00000000-0000-0000-0000-000000000001/thumbnail")]
    public async Task Every_owner_route_is_401_for_an_anonymous_caller(string path)
    {
        using var response = await Client.GetAsync(Route + path, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Admin_list_is_401_for_an_anonymous_caller()
    {
        using var response = await Client.GetAsync(AdminRoute, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Range_request_returns_206_with_the_slice()
    {
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId, Bytes, "clip.mp4", "video/mp4", FileKind.Video);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Route}/{file.Id}/content");
        request.Headers.Range = new RangeHeaderValue(10, 19);

        using var response = await Client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.PartialContent);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Bytes[10..20]);
        response.Content.Headers.ContentRange!.ToString().ShouldBe($"bytes 10-19/{Bytes.Length}");
        response.Content.Headers.ContentType!.MediaType.ShouldBe("video/mp4");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        await ShouldBeClosedAsync(file.StorageKey);
    }

    [Fact]
    public async Task Invalid_multi_and_past_end_ranges_never_500()
    {
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId, Bytes, "clip.mp4", "video/mp4", FileKind.Video);
        var content = $"{Route}/{file.Id}/content";

        // A malformed range is ignored: the whole file.
        foreach (var malformed in new[] { "bytes=abc", "bytes=5-2", "lines=0-5", "bytes=", "bytes=--1" })
        {
            using var response = await GetWithRangeAsync(content, malformed);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, malformed);
            (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Bytes, malformed);
        }

        // More than one range is answered with the whole file (ASP.NET Core serves single ranges only), never multipart/byteranges.
        using (var multi = await GetWithRangeAsync(content, "bytes=0-1,5-6"))
        {
            multi.StatusCode.ShouldBe(HttpStatusCode.OK);
            multi.Content.Headers.ContentType!.MediaType.ShouldBe("video/mp4");
            (await multi.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Bytes);
        }

        // A range that starts past the end cannot be satisfied.
        using (var pastEnd = await GetWithRangeAsync(content, $"bytes={Bytes.Length}-"))
        {
            pastEnd.StatusCode.ShouldBe(HttpStatusCode.RequestedRangeNotSatisfiable);
            pastEnd.Content.Headers.ContentRange!.ToString().ShouldBe($"bytes */{Bytes.Length}");
        }

        // A range that ends past the end is cut to the last byte.
        using (var overlong = await GetWithRangeAsync(content, "bytes=95-500"))
        {
            overlong.StatusCode.ShouldBe(HttpStatusCode.PartialContent);
            (await overlong.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Bytes[95..]);
        }

        await ShouldBeClosedAsync(file.StorageKey);
    }

    [Fact]
    public async Task Scanning_and_quarantined_content_returns_409_not_available()
    {
        var owner = await SignInAsync();
        var scanning = await SeedAsync(owner.UserId, Bytes, "photo.png", "image/png", FileKind.Image, FileStatus.Scanning);
        var quarantined = await SeedAsync(owner.UserId, Bytes, "photo.png", "image/png", FileKind.Image, FileStatus.Quarantined);

        foreach (var (file, status) in new[] { (scanning, "Scanning"), (quarantined, "Quarantined") })
        {
            using var content = await Client.GetAsync($"{Route}/{file.Id}/content", Ct);
            await ShouldBeProblemAsync(content, HttpStatusCode.Conflict, "files.not_available");
            using var thumbnail = await Client.GetAsync($"{Route}/{file.Id}/thumbnail", Ct);
            await ShouldBeProblemAsync(thumbnail, HttpStatusCode.Conflict, "files.not_available");

            // The metadata still answers, so a client can poll the status.
            using var metadata = await Client.GetAsync($"{Route}/{file.Id}", Ct);
            metadata.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await metadata.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("status").GetString().ShouldBe(status);
        }
    }

    [Fact]
    public async Task Content_type_is_the_detected_type_and_has_nosniff()
    {
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId, Pdf, "report.pdf", "application/pdf", FileKind.Document, declaredContentType: "text/html");

        using var response = await Client.GetAsync($"{Route}/{file.Id}/content?inline=true", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.ToString().ShouldBe("application/pdf");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
    }

    [Fact]
    public async Task Inline_only_for_image_pdf_video()
    {
        var owner = await SignInAsync();
        var cases = new[]
        {
            (File: await SeedAsync(owner.UserId, Bytes, "photo.png", "image/png", FileKind.Image), Inline: true),
            (File: await SeedAsync(owner.UserId, Pdf, "report.pdf", "application/pdf", FileKind.Document), Inline: true),
            (File: await SeedAsync(owner.UserId, Bytes, "clip.webm", "video/webm", FileKind.Video), Inline: true),
            (File: await SeedAsync(owner.UserId, Bytes, "notes.txt", "text/plain", FileKind.Document), Inline: false),
            (File: await SeedAsync(owner.UserId, Bytes, "letter.docx", Docx, FileKind.Document), Inline: false),
        };

        foreach (var (file, inline) in cases)
        {
            using var asked = await Client.GetAsync($"{Route}/{file.Id}/content?inline=true", Ct);
            asked.StatusCode.ShouldBe(HttpStatusCode.OK, file.OriginalFileName);
            asked.Content.Headers.ContentDisposition!.DispositionType.ShouldBe(inline ? "inline" : "attachment", file.OriginalFileName);

            using var notAsked = await Client.GetAsync($"{Route}/{file.Id}/content", Ct);
            notAsked.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment", file.OriginalFileName);
            notAsked.Content.Headers.ContentDisposition.FileNameStar.ShouldBe(file.OriginalFileName);
        }
    }

    [Fact]
    public async Task Hostile_stored_name_is_encoded_in_content_disposition()
    {
        // Stored directly, past the sanitiser, to prove the header is safe whatever the column holds.
        const string Hostile = "résumé 日本 \"q\"; filename=x.exe\r\nX-Injected: yes.pdf";
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId, Pdf, Hostile, "application/pdf", FileKind.Document);

        using var response = await Client.GetAsync($"{Route}/{file.Id}/content", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.Contains("X-Injected").ShouldBeFalse();
        response.Content.Headers.Contains("X-Injected").ShouldBeFalse();
        var raw = response.Content.Headers.GetValues("Content-Disposition").ShouldHaveSingleItem();
        raw.ShouldAllBe(character => character >= 0x20 && character < 0x7F);
        raw.ShouldContain("filename*=UTF-8''");
        var disposition = response.Content.Headers.ContentDisposition!;
        disposition.DispositionType.ShouldBe("attachment");
        disposition.FileNameStar.ShouldBe(Hostile);
    }

    [Fact]
    public async Task List_pages_by_cursor_and_only_lists_own_files()
    {
        var owner = await SignInAsync();
        var other = Guid.NewGuid();
        var own = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            Factory.Time.Advance(TimeSpan.FromSeconds(1));
            own.Add((await SeedAsync(owner.UserId, Bytes[..(10 + i)], $"file{i}.png", "image/png", FileKind.Image)).Id);
            await SeedAsync(other, Bytes, $"other{i}.png", "image/png", FileKind.Image);
        }

        var pages = await WalkAsync($"{Route}?pageSize=2&includeTotalCount=true");

        pages.Count.ShouldBe(3);
        pages.SelectMany(page => page.Ids).ShouldBe(own.AsEnumerable().Reverse());
        pages[0].Body.GetProperty("totalCount").GetInt64().ShouldBe(5);
        var item = pages[0].Body.GetProperty("items")[0];
        item.GetProperty("fileName").GetString().ShouldBe("file4.png");
        item.GetProperty("contentType").GetString().ShouldBe("image/png");
        item.GetProperty("kind").GetString().ShouldBe("Image");
        item.GetProperty("status").GetString().ShouldBe("Available");
        item.GetProperty("sizeBytes").GetInt64().ShouldBe(14);
        item.GetProperty("hasThumbnail").GetBoolean().ShouldBeFalse();
        item.TryGetProperty("checksumSha256", out _).ShouldBeFalse();
        item.TryGetProperty("ownerUserId", out _).ShouldBeFalse();

        // The other sorts of the allow-list, and a sort outside it.
        var bySize = await WalkAsync($"{Route}?pageSize=2&sort=sizeBytes");
        bySize.SelectMany(page => page.Ids).ShouldBe(own);
        var byName = await WalkAsync($"{Route}?pageSize=2&sort=-fileName");
        byName.SelectMany(page => page.Ids).ShouldBe(own.AsEnumerable().Reverse());
        using var unknown = await Client.GetAsync($"{Route}?sort=storageKey", Ct);
        await ShouldBeProblemAsync(unknown, HttpStatusCode.BadRequest, "pagination.invalid_sort");
        using var tooLarge = await Client.GetAsync($"{Route}?pageSize=101", Ct);
        tooLarge.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Admin_list_needs_the_view_permission()
    {
        await SignInAsync();
        using (var forbidden = await Client.GetAsync(AdminRoute, Ct))
        {
            forbidden.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        await SignInAsync(ViewPermission);
        using var allowed = await Client.GetAsync(AdminRoute, Ct);

        allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Admin_list_filters_by_owner_and_status()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var firstAvailable = await SeedAsync(first, Bytes, "a.png", "image/png", FileKind.Image);
        Factory.Time.Advance(TimeSpan.FromSeconds(1));
        var firstQuarantined = await SeedAsync(first, Bytes, "b.png", "image/png", FileKind.Image, FileStatus.Quarantined);
        Factory.Time.Advance(TimeSpan.FromSeconds(1));
        var secondScanning = await SeedAsync(second, Bytes, "c.png", "image/png", FileKind.Image, FileStatus.Scanning);
        await SignInAsync(ViewPermission);

        (await WalkAsync(AdminRoute)).SelectMany(page => page.Ids).ShouldBe([secondScanning.Id, firstQuarantined.Id, firstAvailable.Id]);
        (await WalkAsync($"{AdminRoute}?ownerUserId={first}")).SelectMany(page => page.Ids).ShouldBe([firstQuarantined.Id, firstAvailable.Id]);
        (await WalkAsync($"{AdminRoute}?status=Quarantined")).SelectMany(page => page.Ids).ShouldBe([firstQuarantined.Id]);
        (await WalkAsync($"{AdminRoute}?ownerUserId={second}&status=Available")).SelectMany(page => page.Ids).ShouldBeEmpty();

        var item = (await WalkAsync($"{AdminRoute}?ownerUserId={second}"))[0].Body.GetProperty("items")[0];
        item.GetProperty("ownerUserId").GetGuid().ShouldBe(second);
        item.GetProperty("status").GetString().ShouldBe("Scanning");

        // A cursor carries its filter: reusing it under another filter is refused.
        var paged = await GetPageAsync($"{AdminRoute}?pageSize=1&ownerUserId={first}");
        using var mismatch = await Client.GetAsync($"{AdminRoute}?pageSize=1&cursor={paged.NextCursor}", Ct);
        await ShouldBeProblemAsync(mismatch, HttpStatusCode.BadRequest, "pagination.cursor_mismatch");
    }

    [Fact]
    public async Task Metadata_never_exposes_storage_keys()
    {
        var owner = await SignInAsync(ViewPermission);
        var file = await SeedAsync(owner.UserId, Bytes, "photo.png", "image/png", FileKind.Image, thumbnail: Thumbnail);

        using var metadata = await Client.GetAsync($"{Route}/{file.Id}", Ct);
        var body = await metadata.Content.ReadAsStringAsync(Ct);
        var json = JsonDocument.Parse(body).RootElement;
        json.GetProperty("id").GetGuid().ShouldBe(file.Id);
        json.GetProperty("fileName").GetString().ShouldBe("photo.png");
        json.GetProperty("contentType").GetString().ShouldBe("image/png");
        json.GetProperty("kind").GetString().ShouldBe("Image");
        json.GetProperty("status").GetString().ShouldBe("Available");
        json.GetProperty("sizeBytes").GetInt64().ShouldBe(Bytes.Length);
        json.GetProperty("checksumSha256").GetString().ShouldBe(Checksum(Bytes));
        json.GetProperty("width").GetInt32().ShouldBe(4);
        json.GetProperty("height").GetInt32().ShouldBe(3);
        json.GetProperty("hasThumbnail").GetBoolean().ShouldBeTrue();
        json.GetProperty("createdAt").GetString().ShouldBe("2026-01-01T00:00:00Z");

        using var list = await Client.GetAsync(Route, Ct);
        using var admin = await Client.GetAsync(AdminRoute, Ct);
        foreach (var text in new[] { body, await list.Content.ReadAsStringAsync(Ct), await admin.Content.ReadAsStringAsync(Ct) })
        {
            text.ShouldContain(file.Id.ToString());
            text.ShouldNotContain("storageKey", Case.Insensitive);
            text.ShouldNotContain(file.StorageKey);
            text.ShouldNotContain(file.ThumbnailStorageKey!);
            text.ShouldNotContain("declaredContentType", Case.Insensitive);
        }
    }

    [Fact]
    public async Task Deleted_files_are_hidden()
    {
        var owner = await SignInAsync(ViewPermission);
        var kept = await SeedAsync(owner.UserId, Bytes, "kept.png", "image/png", FileKind.Image, thumbnail: Thumbnail);
        var deleted = await SeedAsync(owner.UserId, Bytes, "gone.png", "image/png", FileKind.Image, thumbnail: Thumbnail);
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Database
                .ExecuteSqlAsync($"UPDATE files.FileObjects SET IsDeleted = 1 WHERE Id = {deleted.Id}", Ct);
        }

        foreach (var path in Paths(deleted.Id))
        {
            using var response = await Client.GetAsync(path, Ct);
            await ShouldBeProblemAsync(response, HttpStatusCode.NotFound, "files.not_found");
        }

        (await WalkAsync($"{Route}?includeTotalCount=true")).SelectMany(page => page.Ids).ShouldBe([kept.Id]);
        (await WalkAsync(AdminRoute)).SelectMany(page => page.Ids).ShouldBe([kept.Id]);
        (await GetPageAsync($"{AdminRoute}?includeTotalCount=true")).Body.GetProperty("totalCount").GetInt64().ShouldBe(1);
    }

    [Fact]
    public async Task Thumbnail_is_served_with_the_thumbnail_content_type()
    {
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId, Bytes, "photo.jpg", "image/jpeg", FileKind.Image, thumbnail: Thumbnail);
        var noThumbnail = await SeedAsync(owner.UserId, Pdf, "report.pdf", "application/pdf", FileKind.Document);

        using var response = await Client.GetAsync($"{Route}/{file.Id}/thumbnail", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Thumbnail);
        response.Content.Headers.ContentType!.ToString().ShouldBe("image/webp");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        response.Headers.ETag!.Tag.ShouldBe($"\"{Checksum(Bytes)}:thumb\"");
        response.Headers.CacheControl!.Private.ShouldBeTrue();
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
        await ShouldBeClosedAsync(file.ThumbnailStorageKey!);

        using var missing = await Client.GetAsync($"{Route}/{noThumbnail.Id}/thumbnail", Ct);
        await ShouldBeProblemAsync(missing, HttpStatusCode.NotFound, "files.not_found");
    }

    [Fact]
    public async Task If_none_match_returns_304()
    {
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId, Bytes, "photo.png", "image/png", FileKind.Image, thumbnail: Thumbnail);

        using var content = await GetWithIfNoneMatchAsync($"{Route}/{file.Id}/content", $"\"{Checksum(Bytes)}\"");
        content.StatusCode.ShouldBe(HttpStatusCode.NotModified);
        (await content.Content.ReadAsByteArrayAsync(Ct)).ShouldBeEmpty();
        using var thumbnail = await GetWithIfNoneMatchAsync($"{Route}/{file.Id}/thumbnail", $"\"{Checksum(Bytes)}:thumb\"");
        thumbnail.StatusCode.ShouldBe(HttpStatusCode.NotModified);

        // The content's tag does not match the thumbnail, nor another tag the content.
        using var crossed = await GetWithIfNoneMatchAsync($"{Route}/{file.Id}/thumbnail", $"\"{Checksum(Bytes)}\"");
        crossed.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var stale = await GetWithIfNoneMatchAsync($"{Route}/{file.Id}/content", "\"00\"");
        stale.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await stale.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(Bytes);

        await ShouldBeClosedAsync(file.StorageKey);
        await ShouldBeClosedAsync(file.ThumbnailStorageKey!);
    }

    [Fact]
    public async Task Missing_blob_returns_404_not_500()
    {
        var logs = new RecordingLoggerProvider();
        await using var host = Factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ILoggerFactory>();
            services.AddSingleton<ILoggerFactory>(_ => new LoggerFactory([logs]));
        }));
        var owner = await SignInAsync();
        var file = await SeedAsync(owner.UserId, Bytes, "photo.png", "image/png", FileKind.Image, thumbnail: Thumbnail, writeBlobs: false);
        using var client = await CreateClientAsync(host);

        using var content = await client.GetAsync($"{Route}/{file.Id}/content", Ct);
        using var thumbnail = await client.GetAsync($"{Route}/{file.Id}/thumbnail", Ct);

        await ShouldBeProblemAsync(content, HttpStatusCode.NotFound, "files.not_found");
        await ShouldBeProblemAsync(thumbnail, HttpStatusCode.NotFound, "files.not_found");
        logs.Entries.Count(entry => entry.StartsWith("Error ", StringComparison.Ordinal) && entry.Contains(file.Id.ToString(), StringComparison.Ordinal))
            .ShouldBe(2);
    }

    private static string[] Paths(Guid id) => [$"{Route}/{id}", $"{Route}/{id}/content", $"{Route}/{id}/thumbnail"];

    private static string Checksum(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>
    /// Saves an <paramref name="ownerUserId"/>'s file in <paramref name="status"/>, created at the clock's instant, with its blob (and a
    /// thumbnail when one is given) in the factory's storage root unless <paramref name="writeBlobs"/> is false. An available file is 4 by 3.
    /// </summary>
    private async Task<FileObject> SeedAsync(
        Guid ownerUserId,
        byte[] bytes,
        string fileName,
        string contentType,
        FileKind kind,
        FileStatus status = FileStatus.Available,
        byte[]? thumbnail = null,
        string? declaredContentType = null,
        bool writeBlobs = true)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IFileStorage>();
        var now = Factory.Time.GetUtcNow();
        var file = FileObject.Create(
            ownerUserId,
            FileStorageKeys.NewFinal(now),
            fileName,
            declaredContentType ?? contentType,
            contentType,
            kind,
            bytes.Length,
            Checksum(bytes),
            now).Value;
        var thumbnailKey = thumbnail is null ? null : FileStorageKeys.NewFinal(now);
        if (writeBlobs)
        {
            await storage.WriteAsync(file.StorageKey, new MemoryStream(bytes), Ct);
            if (thumbnail is not null)
            {
                await storage.WriteAsync(thumbnailKey!, new MemoryStream(thumbnail), Ct);
            }
        }

        if (status == FileStatus.Available)
        {
            file.MarkAvailable(bytes.Length, Checksum(bytes), 4, 3, thumbnailKey).IsSuccess.ShouldBeTrue();
        }
        else if (status == FileStatus.Quarantined)
        {
            file.Quarantine().IsSuccess.ShouldBeTrue();
        }

        scope.ServiceProvider.GetRequiredService<IFileObjectRepository>().Add(file);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(Ct);
        return file;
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

    /// <summary>
    /// Proves no stream is left open on the blob: an exclusive open succeeds. The response can reach the client a moment before the
    /// executor's dispose runs, so it tries for up to five seconds.
    /// </summary>
    private async Task ShouldBeClosedAsync(string storageKey)
    {
        var path = Path.Combine(Factory.FilesRootPath, storageKey);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var exclusive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return;
            }
            catch (IOException) when (attempt < 50)
            {
                await Task.Delay(100, Ct);
            }
        }
    }

    private async Task<HttpResponseMessage> GetWithRangeAsync(string path, string range)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Range", range).ShouldBeTrue();
        return await Client.SendAsync(request, Ct);
    }

    private async Task<HttpResponseMessage> GetWithIfNoneMatchAsync(string path, string entityTag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(entityTag));
        return await Client.SendAsync(request, Ct);
    }

    /// <summary>Every page from <paramref name="firstPage"/> on, following the next cursors.</summary>
    private async Task<List<Page>> WalkAsync(string firstPage)
    {
        var pages = new List<Page> { await GetPageAsync(firstPage) };
        var separator = firstPage.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        while (pages[^1].NextCursor is { } cursor)
        {
            pages.Add(await GetPageAsync($"{firstPage}{separator}cursor={Uri.EscapeDataString(cursor)}"));
        }

        return pages;
    }

    private async Task<Page> GetPageAsync(string path)
    {
        using var response = await Client.GetAsync(path, Ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body.ToString());
        return new Page(body);
    }

    private static async Task ShouldBeProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.ShouldBe(status);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("code").GetString().ShouldBe(code);
    }

    private sealed record Page(JsonElement Body)
    {
        public List<Guid> Ids { get; } = [.. Body.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid())];

        public string? NextCursor => Body.GetProperty("nextCursor").GetString();
    }
}
