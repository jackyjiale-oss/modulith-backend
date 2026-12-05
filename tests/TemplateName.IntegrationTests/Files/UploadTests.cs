using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TemplateName.Infrastructure.Common.Idempotency;
using TemplateName.IntegrationTests.Infrastructure;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Infrastructure.Persistence;
using TemplateName.Web.Common.Security;

namespace TemplateName.IntegrationTests.Files;

/// <summary>
/// <c>POST /api/v1/files</c> end to end: the multipart body is streamed into the handler, every refusal is a <c>files.*</c> problem, and a
/// refused upload leaves no row and no blob.
/// </summary>
public sealed class UploadTests(IntegrationTestWebAppFactory factory) : IntegrationTestBase(factory)
{
    private const string Route = "/api/v1/files";
    private const string Boundary = "upload-tests-boundary";

    // The smallest headers the sniffer recognises, followed by a few bytes of body.
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, .. "JFIF"u8, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9];
    private static readonly byte[] Pdf = "%PDF-1.4\n1 0 obj << /Type /Catalog >> endobj\ntrailer << /Root 1 0 R >>\n%%EOF\n"u8.ToArray();
    private static readonly byte[] Mp4 = [0x00, 0x00, 0x00, 0x18, .. "ftypisom"u8, 0x00, 0x00, 0x02, 0x00, .. "isomiso2"u8, 0x00, 0x00, 0x00, 0x08, .. "mdat"u8];

    [Fact]
    public async Task Uploads_each_allowed_kind()
    {
        var user = await SignInAsync();

        foreach (var (bytes, fileName, contentType, kind) in new[]
        {
            (Jpeg, "photo.jpg", "image/jpeg", FileKind.Image),
            (Pdf, "report.pdf", "application/pdf", FileKind.Document),
            (Mp4, "clip.mp4", "video/mp4", FileKind.Video),
        })
        {
            using var response = await Client.PostAsync(Route, FileContent(bytes, fileName, contentType), Ct);

            response.StatusCode.ShouldBe(HttpStatusCode.Created, fileName);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            var id = body.GetProperty("id").GetGuid();
            body.GetProperty("status").GetString().ShouldBe("Scanning");
            response.Headers.Location!.OriginalString.ShouldBe($"{Route}/{id}");

            var stored = await FindAsync(id);
            stored.ShouldNotBeNull();
            stored.OwnerUserId.ShouldBe(user.UserId);
            stored.OriginalFileName.ShouldBe(fileName);
            stored.Kind.ShouldBe(kind);
            stored.SizeBytes.ShouldBe(bytes.Length);
            File.ReadAllBytes(Path.Combine(Factory.FilesRootPath, stored.StorageKey)).ShouldBe(bytes);
        }
    }

    [Fact]
    public async Task Oversize_returns_413_and_no_blob_on_disk()
    {
        var root = NewRoot();
        await using var host = HostWith(("Files:Kinds:Image:MaxBytes", "1024"), ("Files:Local:RootPath", root));
        await SignInAsync();
        using var client = await CreateClientAsync(host);

        using var response = await client.PostAsync(Route, FileContent(Padded(Jpeg, 4096), "big.jpg", "image/jpeg"), Ct);

        await ShouldBeProblemAsync(response, HttpStatusCode.RequestEntityTooLarge, "files.too_large");
        BlobsUnder(root).ShouldBeEmpty();
        (await CountRowsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Content_length_over_the_ceiling_returns_413_before_the_body_is_read()
    {
        await using var host = HostWith(
            ("Files:Kinds:Image:MaxBytes", "1024"),
            ("Files:Kinds:Document:MaxBytes", "1024"),
            ("Files:Kinds:Video:MaxBytes", "1024"),
            ("Files:Local:RootPath", NewRoot()));
        await SignInAsync();
        using var client = await CreateClientAsync(host);

        // A text field past the 8 KiB field limit: read, it would be a 400; refused on Content-Length (1 MiB + 1 KiB ceiling), it is a 413.
        var field = new string('a', (1024 * 1024) + 4096);
        using var response = await client.PostAsync(Route, Raw(Field("note", field), FilePart(Jpeg, "photo.jpg", "image/jpeg")), Ct);

        await ShouldBeProblemAsync(response, HttpStatusCode.RequestEntityTooLarge, "files.too_large");
    }

    [Fact]
    public async Task Mismatch_returns_415()
    {
        await SignInAsync();

        using var response = await Client.PostAsync(Route, FileContent(Pdf, "photo.jpg", "image/jpeg"), Ct);

        await ShouldBeProblemAsync(response, HttpStatusCode.UnsupportedMediaType, "files.content_mismatch");
        (await CountRowsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Quota_returns_409()
    {
        var root = NewRoot();
        await using var host = HostWith(("Files:MaxBytesPerUser", "30"), ("Files:Local:RootPath", root));
        await SignInAsync();
        using var client = await CreateClientAsync(host);

        using var first = await client.PostAsync(Route, FileContent(Jpeg, "small.jpg", "image/jpeg"), Ct);
        using var second = await client.PostAsync(Route, FileContent(Jpeg, "again.jpg", "image/jpeg"), Ct);

        first.StatusCode.ShouldBe(HttpStatusCode.Created);
        await ShouldBeProblemAsync(second, HttpStatusCode.Conflict, "files.quota_exceeded");
        (await CountRowsAsync()).ShouldBe(1);
        BlobsUnder(root).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Anonymous_returns_401()
    {
        using var response = await Client.PostAsync(Route, FileContent(Jpeg, "photo.jpg", "image/jpeg"), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await CountRowsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task No_file_part_returns_400()
    {
        await SignInAsync();

        using var response = await Client.PostAsync(Route, Raw(Field("note", "hello")), Ct);

        await ShouldBeProblemAsync(response, HttpStatusCode.BadRequest, "files.malformed_upload");
    }

    [Fact]
    public async Task Second_file_part_is_ignored_and_only_the_first_is_stored()
    {
        await SignInAsync();

        using var response = await Client.PostAsync(
            Route,
            Raw(FilePart(Jpeg, "first.jpg", "image/jpeg"), FilePart(Pdf, "second.pdf", "application/pdf")),
            Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        (await CountRowsAsync()).ShouldBe(1);
        (await FindAsync(id))!.OriginalFileName.ShouldBe("first.jpg");
    }

    [Fact]
    public async Task Text_field_before_the_file_still_uploads()
    {
        await SignInAsync();

        using var response = await Client.PostAsync(
            Route,
            Raw(Field("note", new string('n', 8 * 1024)), FilePart(Jpeg, "photo.jpg", "image/jpeg")),
            Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await CountRowsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Text_field_over_8_KiB_returns_400_and_stores_nothing()
    {
        var root = NewRoot();
        await using var host = HostWith(("Files:Local:RootPath", root));
        await SignInAsync();
        using var client = await CreateClientAsync(host);

        using var response = await client.PostAsync(
            Route,
            Raw(Field("note", new string('n', (8 * 1024) + 1)), FilePart(Jpeg, "photo.jpg", "image/jpeg")),
            Ct);

        await ShouldBeProblemAsync(response, HttpStatusCode.BadRequest, "files.malformed_upload");
        (await CountRowsAsync()).ShouldBe(0);
        BlobsUnder(root).ShouldBeEmpty();
    }

    [Fact]
    public async Task Zero_byte_file_returns_400()
    {
        await SignInAsync();

        using var response = await Client.PostAsync(Route, FileContent([], "empty.jpg", "image/jpeg"), Ct);

        await ShouldBeProblemAsync(response, HttpStatusCode.BadRequest, "files.malformed_upload");
        (await CountRowsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Upload_endpoint_is_not_idempotent()
    {
        UploadEndpoint().Metadata.GetMetadata<IdempotentEndpointMetadata>().ShouldBeNull();
        await SignInAsync();

        var ids = new List<Guid>();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = FileContent(Jpeg, "photo.jpg", "image/jpeg") };
            request.Headers.Add("Idempotency-Key", "same-key-for-both");
            using var response = await Client.SendAsync(request, Ct);

            response.StatusCode.ShouldBe(HttpStatusCode.Created);
            response.Headers.Contains("Idempotency-Replayed").ShouldBeFalse();
            ids.Add((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid());
        }

        ids.Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task Missing_filename_returns_400()
    {
        await SignInAsync();

        // Without a file name the part is an ordinary field, so the upload has no file part.
        var part = Encoding.UTF8.GetBytes("Content-Disposition: form-data; name=\"file\"\r\nContent-Type: image/jpeg\r\n\r\n").Concat(Jpeg).ToArray();
        using var response = await Client.PostAsync(Route, Raw(part), Ct);

        await ShouldBeProblemAsync(response, HttpStatusCode.BadRequest, "files.malformed_upload");
        (await CountRowsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Non_multipart_content_type_returns_400()
    {
        await SignInAsync();
        using var content = new ByteArrayContent(Jpeg);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");

        using var response = await Client.PostAsync(Route, content, Ct);

        await ShouldBeProblemAsync(response, HttpStatusCode.BadRequest, "files.malformed_upload");
    }

    [Fact]
    public void Global_body_limit_is_unchanged()
        => Factory.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.MaxRequestBodySize.ShouldBe(10485760);

    [Fact]
    public void The_rate_limit_policy_is_applied()
        => UploadEndpoint().Metadata.GetMetadata<EnableRateLimitingAttribute>().ShouldNotBeNull().PolicyName.ShouldBe(RateLimitPolicies.FilesUpload);

    private RouteEndpoint UploadEndpoint()
        => Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Single(endpoint => endpoint.RoutePattern.RawText?.TrimEnd('/') == Route
                && endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains("POST") == true);

    private WebApplicationFactory<Program> HostWith(params (string Key, string Value)[] settings)
        => Factory.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        });

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "TemplateName.Files.UploadTests", Guid.NewGuid().ToString("N"));

    /// <summary>Every file under <paramref name="root"/>, the temporary and partial folders included.</summary>
    private static List<string> BlobsUnder(string root)
        => Directory.Exists(root) ? [.. Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)] : [];

    private static byte[] Padded(byte[] head, int length) => [.. head, .. new byte[length - head.Length]];

    private static MultipartFormDataContent FileContent(byte[] bytes, string fileName, string contentType)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return new MultipartFormDataContent { { file, "file", fileName } };
    }

    private static byte[] Field(string name, string value)
        => Encoding.UTF8.GetBytes($"Content-Disposition: form-data; name=\"{name}\"\r\n\r\n{value}");

    private static byte[] FilePart(byte[] bytes, string fileName, string contentType)
        => [.. Encoding.UTF8.GetBytes($"Content-Disposition: form-data; name=\"file\"; filename=\"{fileName}\"\r\nContent-Type: {contentType}\r\n\r\n"), .. bytes];

    /// <summary>A multipart body written by hand from <paramref name="parts"/> (each its headers, a blank line and its content).</summary>
    private static ByteArrayContent Raw(params byte[][] parts)
    {
        using var body = new MemoryStream();
        foreach (var part in parts)
        {
            body.Write(Encoding.ASCII.GetBytes($"--{Boundary}\r\n"));
            body.Write(part);
            body.Write("\r\n"u8);
        }

        body.Write(Encoding.ASCII.GetBytes($"--{Boundary}--\r\n"));
        var content = new ByteArrayContent(body.ToArray());
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={Boundary}");
        return content;
    }

    private static async Task ShouldBeProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.ShouldBe(status);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("code").GetString().ShouldBe(code);
    }

    private async Task<FileObject?> FindAsync(Guid id)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Set<FileObject>().AsNoTracking()
            .SingleOrDefaultAsync(file => file.Id == id, Ct);
    }

    private async Task<int> CountRowsAsync()
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<FilesDbContext>().Set<FileObject>().CountAsync(Ct);
    }
}
