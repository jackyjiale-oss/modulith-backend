using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using TemplateName.Infrastructure.Common.Outbox;
using TemplateName.IntegrationTests.Infrastructure;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Infrastructure.Persistence;
using TemplateName.UnitTests.Files.Video;

namespace TemplateName.IntegrationTests.Files;

/// <summary>
/// A video upload end to end through processing with <c>Files:Video:FfmpegPath</c> set to the fake ffmpeg
/// (tests/TemplateName.Tests.FakeFfmpeg): the poster becomes the thumbnail, a missing or failing ffmpeg leaves the video available without
/// one, and a path that is not a working ffmpeg stops the host from starting.
/// </summary>
public sealed class VideoThumbnailTests(IntegrationTestWebAppFactory factory) : IntegrationTestBase(factory)
{
    private const string Route = "/api/v1/files";
    private const string Setting = "Files:Video:FfmpegPath";

    // The smallest headers the sniffer recognises as an MP4, followed by a few bytes of body.
    private static readonly byte[] Mp4 = [0x00, 0x00, 0x00, 0x18, .. "ftypisom"u8, 0x00, 0x00, 0x02, 0x00, .. "isomiso2"u8, 0x00, 0x00, 0x00, 0x08, .. "mdat"u8];

    [Fact]
    public async Task Mp4_gets_a_webp_thumbnail_when_ffmpeg_is_configured()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png, FramePng(64, 36));
        await using var host = HostWith((Setting, fake.Path));
        await SignInAsync();
        using var client = await CreateClientAsync(host);

        var id = await UploadMp4Async(client);
        await DispatchFilesOutboxAsync(host);

        var file = await FindAsync(id);
        file.Status.ShouldBe(FileStatus.Available);
        file.ThumbnailStorageKey.ShouldNotBeNull();
        file.Width.ShouldBeNull();
        file.Height.ShouldBeNull();
        fake.Runs.ShouldBe(2); // the startup check's -version, then the one poster run

        using var response = await client.GetAsync($"{Route}/{id}/thumbnail", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("image/webp");
        using var codec = SKCodec.Create(new MemoryStream(await response.Content.ReadAsByteArrayAsync(Ct)));
        codec.EncodedFormat.ShouldBe(SKEncodedImageFormat.Webp);
    }

    [Fact]
    public async Task Mp4_has_no_thumbnail_when_ffmpeg_is_not_configured()
    {
        await SignInAsync();

        var id = await UploadMp4Async(Client);
        await DispatchFilesOutboxAsync(Factory);

        var file = await FindAsync(id);
        file.Status.ShouldBe(FileStatus.Available);
        file.ThumbnailStorageKey.ShouldBeNull();
        using var response = await Client.GetAsync($"{Route}/{id}/thumbnail", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_failing_ffmpeg_still_leaves_the_video_available()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.ExitNonZero);
        await using var host = HostWith((Setting, fake.Path));
        await SignInAsync();
        using var client = await CreateClientAsync(host);

        var id = await UploadMp4Async(client);
        await DispatchFilesOutboxAsync(host);

        var file = await FindAsync(id);
        file.Status.ShouldBe(FileStatus.Available);
        file.ThumbnailStorageKey.ShouldBeNull();
        fake.Runs.ShouldBeGreaterThan(1);
    }

    [Fact]
    public void A_bad_path_refuses_to_start_the_host()
    {
        var missing = Path.Combine(Path.GetTempPath(), "Template Name Ffmpeg Missing", Guid.NewGuid().ToString("N"), "ffmpeg");
        using var host = HostWith((Setting, missing));

        var failure = Should.Throw<InvalidOperationException>(() => host.CreateClient());

        failure.Message.ShouldContain(Setting);
    }

    private WebApplicationFactory<Program> HostWith(params (string Key, string Value)[] settings)
        => Factory.WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        });

    private static byte[] FramePng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.SteelBlue);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static async Task<Guid> UploadMp4Async(HttpClient client)
    {
        var part = new ByteArrayContent(Mp4);
        part.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        using var content = new MultipartFormDataContent { { part, "file", "clip.mp4" } };
        using var response = await client.PostAsync(Route, content, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return body.GetProperty("id").GetGuid();
    }

    /// <summary>Runs the Files outbox dispatcher of <paramref name="host"/> until it finds nothing due.</summary>
    private static async Task DispatchFilesOutboxAsync(WebApplicationFactory<Program> host)
    {
        const int MaxRounds = 100;
        var dispatcher = host.Services.GetRequiredService<OutboxDispatcher<FilesDbContext>>();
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
}
