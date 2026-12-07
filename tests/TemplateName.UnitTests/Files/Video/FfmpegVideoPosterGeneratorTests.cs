using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SkiaSharp;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Application.Processing;
using TemplateName.Modules.Files.Infrastructure.Video;
using TemplateName.UnitTests.Files.Processing;

namespace TemplateName.UnitTests.Files.Video;

/// <summary>
/// The ffmpeg poster generator against the fake ffmpeg (tests/TemplateName.Tests.FakeFfmpeg): the arguments it passes, the limits it
/// enforces (timeout, output cap, process tree), the retry at offset zero, the temporary copy and the error messages. One test runs a real
/// ffmpeg when <c>FFMPEG_PATH</c> names one.
/// </summary>
public sealed class FfmpegVideoPosterGeneratorTests : IDisposable
{
    private const string StorageKey = "2026/12/0f8fad5bd9cb469fa165c1c1b5d6a1e2";
    private const string ExitedPrefix = "ffmpeg exited with code 3: ";
    private const int MessageBound = 200;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "Template Name Ffmpeg Tests", Guid.NewGuid().ToString("N"));
    private readonly InMemoryStorage _storage = new();

    public FfmpegVideoPosterGeneratorTests()
    {
        Directory.CreateDirectory(_scratch);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Png_scenario_returns_the_frame()
    {
        var frame = ImageFixtures.Png(32, 18);
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png, frame);
        var input = Video("clip");

        await using var poster = await Generator(fake.Path, new FixedResolver(input)).CreatePosterAsync(StorageKey, "video/mp4", Cancel);

        ReadAll(poster.ShouldNotBeNull()).ShouldBe(frame);
        fake.Runs.ShouldBe(1);
        fake.ReceivedArguments.ShouldBe(
        [
            "-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file", "-ss", "1", "-f", "mov", "-i", input,
            "-frames:v", "1", "-an", "-sn", "-dn",
            "-vf", "scale=w='min(1280,iw)':h='min(1280,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2",
            "-f", "image2pipe", "-c:v", "png", "pipe:1",
        ]);
    }

    [Fact]
    public async Task The_returned_stream_is_read_only()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);

        await using var poster = await Generator(fake.Path, new FixedResolver(Video("clip"))).CreatePosterAsync(StorageKey, "video/webm", Cancel);

        poster.ShouldNotBeNull().CanWrite.ShouldBeFalse();
        fake.ReceivedArguments.ShouldContain("matroska");
    }

    [Fact]
    public async Task Non_zero_exit_throws_VideoPosterException()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.ExitNonZero);

        var exception = await Should.ThrowAsync<VideoPosterException>(
            () => Generator(fake.Path, new FixedResolver(Video("clip"))).CreatePosterAsync(StorageKey, "video/mp4", Cancel));

        exception.Message.ShouldContain("exited with code 3");
        exception.Message.ShouldContain("simulated failure");
    }

    [Fact]
    public async Task Junk_output_throws()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Junk);

        var exception = await Should.ThrowAsync<VideoPosterException>(
            () => Generator(fake.Path, new FixedResolver(Video("clip"))).CreatePosterAsync(StorageKey, "video/mp4", Cancel));

        exception.Message.ShouldContain("not a PNG");
    }

    [Fact]
    public async Task Output_over_the_cap_throws_and_the_process_is_gone()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.HugeOutput);

        var exception = await Should.ThrowAsync<VideoPosterException>(
            () => Generator(fake.Path, new FixedResolver(Video("clip")), maxFrameBytes: 1024 * 1024, timeout: TimeSpan.FromSeconds(60))
                .CreatePosterAsync(StorageKey, "video/mp4", Cancel));

        exception.Message.ShouldContain("wrote more than 1048576 bytes");
        await WaitUntilAsync(() => CountRunning(fake) == 0);
        CountRunning(fake).ShouldBe(0);
    }

    [Fact]
    public async Task Timeout_kills_the_process_tree_and_throws()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Sleep);

        var exception = await Should.ThrowAsync<VideoPosterException>(
            () => Generator(fake.Path, new FixedResolver(Video("clip")), timeout: TimeSpan.FromSeconds(3))
                .CreatePosterAsync(StorageKey, "video/mp4", Cancel));

        exception.Message.ShouldContain("timed out after 00:00:03");
        var childId = fake.ChildProcessId.ShouldNotBeNull("the grandchild must have started for the tree kill to be proven");
        await WaitUntilAsync(() => CountRunning(fake) == 0 && !IsRunning(childId));
        CountRunning(fake).ShouldBe(0);
        IsRunning(childId).ShouldBeFalse();
    }

    [Fact]
    public async Task Cancellation_kills_the_process_and_propagates()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Sleep);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var generator = Generator(fake.Path, new FixedResolver(Video("clip")), timeout: TimeSpan.FromMinutes(5));

        var run = generator.CreatePosterAsync(StorageKey, "video/mp4", cancellation.Token);
        await WaitUntilAsync(() => fake.ChildProcessId is not null);
        var childId = fake.ChildProcessId!.Value;
        IsRunning(childId).ShouldBeTrue();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await WaitUntilAsync(() => CountRunning(fake) == 0 && !IsRunning(childId));
        CountRunning(fake).ShouldBe(0);
        IsRunning(childId).ShouldBeFalse();
    }

    [Fact]
    public async Task Chatty_stderr_does_not_deadlock()
    {
        var frame = ImageFixtures.Png(16, 9);
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.ChattyStderrThenPng, frame);
        var clock = Stopwatch.StartNew();

        await using var poster = await Generator(fake.Path, new FixedResolver(Video("clip")), timeout: TimeSpan.FromSeconds(20))
            .CreatePosterAsync(StorageKey, "video/mp4", Cancel);

        ReadAll(poster.ShouldNotBeNull()).ShouldBe(frame);
        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Empty_output_retries_once_at_offset_zero()
    {
        var frame = ImageFixtures.Png(16, 9);
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.EmptyUnlessOffsetZero, frame);

        await using var poster = await Generator(fake.Path, new FixedResolver(Video("clip")), posterOffset: TimeSpan.FromSeconds(1))
            .CreatePosterAsync(StorageKey, "video/mp4", Cancel);

        ReadAll(poster.ShouldNotBeNull()).ShouldBe(frame);
        fake.Runs.ShouldBe(2);
        var arguments = fake.ReceivedArguments.ToList();
        arguments[arguments.IndexOf("-ss") + 1].ShouldBe("0");
    }

    [Fact]
    public async Task With_a_zero_offset_there_is_no_retry()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Empty);

        var exception = await Should.ThrowAsync<VideoPosterException>(
            () => Generator(fake.Path, new FixedResolver(Video("clip")), posterOffset: TimeSpan.Zero)
                .CreatePosterAsync(StorageKey, "video/mp4", Cancel));

        exception.Message.ShouldContain("produced no frame");
        fake.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task Empty_output_after_the_retry_throws()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Empty);

        var exception = await Should.ThrowAsync<VideoPosterException>(
            () => Generator(fake.Path, new FixedResolver(Video("clip")), posterOffset: TimeSpan.FromSeconds(1))
                .CreatePosterAsync(StorageKey, "video/mp4", Cancel));

        exception.Message.ShouldContain("produced no frame");
        fake.Runs.ShouldBe(2);
    }

    [Fact]
    public async Task A_path_with_spaces_is_passed_exactly()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);
        var input = Video("Lee Jia Le é", "vidéo 1 it's.mp4");

        await using var poster = await Generator(fake.Path, new FixedResolver(input)).CreatePosterAsync(StorageKey, "video/mp4", Cancel);

        poster.ShouldNotBeNull();
        Path.GetDirectoryName(fake.Path).ShouldNotBeNull().ShouldContain(" ");
        var arguments = fake.ReceivedArguments.ToList();
        arguments[arguments.IndexOf("-i") + 1].ShouldBe(input);
        arguments.Count.ShouldBe(24);
    }

    [Fact]
    public async Task The_copy_fallback_deletes_its_temporary_file()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);
        _storage.Blobs[StorageKey] = [1, 2, 3, 4, 5];

        await using (var poster = await Generator(fake.Path, new FixedResolver(null)).CreatePosterAsync(StorageKey, "video/mp4", Cancel))
        {
            poster.ShouldNotBeNull();
        }

        var copy = InputOf(fake);
        Path.IsPathFullyQualified(copy).ShouldBeTrue();
        copy.ShouldStartWith(Path.GetTempPath());
        Path.GetFileName(Path.GetDirectoryName(copy)).ShouldNotBeNull().ShouldStartWith("TemplateName.Ffmpeg-");
        File.Exists(copy).ShouldBeFalse();
        Directory.Exists(Path.GetDirectoryName(copy)).ShouldBeFalse();
    }

    [Fact]
    public async Task The_copy_fallback_deletes_its_temporary_file_after_a_failure()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.ExitNonZero);
        _storage.Blobs[StorageKey] = [1, 2, 3];

        await Should.ThrowAsync<VideoPosterException>(
            () => Generator(fake.Path, new FixedResolver(null)).CreatePosterAsync(StorageKey, "video/mp4", Cancel));

        var copy = InputOf(fake);
        File.Exists(copy).ShouldBeFalse();
        Directory.Exists(Path.GetDirectoryName(copy)).ShouldBeFalse();
    }

    [Fact]
    public async Task The_copy_fallback_holds_the_blob_during_the_run_and_deletes_it_after_a_cancellation()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Sleep);
        byte[] blob = [9, 8, 7, 6, 5, 4, 3, 2, 1];
        _storage.Blobs[StorageKey] = blob;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Cancel);

        var run = Generator(fake.Path, new FixedResolver(null), timeout: TimeSpan.FromMinutes(5))
            .CreatePosterAsync(StorageKey, "video/mp4", cancellation.Token);
        await WaitUntilAsync(() => fake.ChildProcessId is not null);
        var copy = InputOf(fake);
        File.ReadAllBytes(copy).ShouldBe(blob);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        File.Exists(copy).ShouldBeFalse();
        Directory.Exists(Path.GetDirectoryName(copy)).ShouldBeFalse();
    }

    [Fact]
    public async Task The_environment_is_cleared_and_stdin_is_closed()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);
        var cleared = await ClearedEnvironmentBaselineAsync(fake);
        Environment.SetEnvironmentVariable("TEMPLATENAME_FFMPEG_TEST_SECRET", "must-not-leak");
        try
        {
            await using var poster = await Generator(fake.Path, new FixedResolver(Video("clip"))).CreatePosterAsync(StorageKey, "video/mp4", Cancel);

            poster.ShouldNotBeNull();
            fake.EnvironmentVariableCount.ShouldBeLessThanOrEqualTo(cleared);
            fake.StdinWasClosed.ShouldBeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMPLATENAME_FFMPEG_TEST_SECRET", null);
        }
    }

    [Fact]
    public async Task The_exception_message_never_contains_raw_stderr()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.HostileStderr);

        var exception = await Should.ThrowAsync<VideoPosterException>(
            () => Generator(fake.Path, new FixedResolver(Video("clip"))).CreatePosterAsync(StorageKey, "video/mp4", Cancel));

        var message = exception.Message;
        message.ShouldStartWith(ExitedPrefix);
        message.Any(char.IsControl).ShouldBeFalse();
        message.ShouldNotContain('\u2028');
        message.ShouldNotContain('\u202E');
        message.ShouldNotContain("  ");
        message.Length.ShouldBeLessThanOrEqualTo(ExitedPrefix.Length + MessageBound);
        message.ShouldContain("first line Forged: entry after a tab after a nul");
        message.ShouldContain("next line sep flipped x");
    }

    [Fact]
    public async Task Trims_the_configured_path()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);

        await using var poster = await Generator("  " + fake.Path + "  ", new FixedResolver(Video("clip")))
            .CreatePosterAsync(StorageKey, "video/mp4", Cancel);

        poster.ShouldNotBeNull();
        fake.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task A_missing_executable_is_wrapped()
    {
        var missing = Path.Combine(_scratch, "no such folder", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");

        var exception = await Should.ThrowAsync<VideoPosterException>(
            () => Generator(missing, new FixedResolver(Video("clip"))).CreatePosterAsync(StorageKey, "video/mp4", Cancel));

        exception.Message.ShouldContain("could not be started");
        exception.InnerException.ShouldNotBeNull();
    }

    [Fact]
    public async Task An_unsupported_content_type_returns_null_without_starting_a_process()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);
        var resolver = new FixedResolver(Video("clip"));

        var poster = await Generator(fake.Path, resolver).CreatePosterAsync(StorageKey, "video/quicktime", Cancel);

        poster.ShouldBeNull();
        fake.Runs.ShouldBe(0);
        resolver.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Real_ffmpeg_makes_a_poster_from_an_mp4()
    {
        var ffmpeg = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(ffmpeg) && File.Exists(ffmpeg), "Set FFMPEG_PATH to an ffmpeg program to run this test.");

        var mp4 = Path.Combine(_scratch, "real clip.mp4");
        await EncodeAsync(ffmpeg!, mp4, "mpeg4");
        await AssertPosterAsync(ffmpeg!, mp4, "video/mp4");

        var webm = Path.Combine(_scratch, "real clip.webm");
        if (await TryEncodeAsync(ffmpeg!, webm, "libvpx"))
        {
            await AssertPosterAsync(ffmpeg!, webm, "video/webm");
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_scratch, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A file still held by a process that is shutting down: the temp folder is cleaned by the system later.
        }
    }

    private FfmpegVideoPosterGenerator Generator(
        string ffmpegPath,
        ILocalFilePathResolver resolver,
        TimeSpan? timeout = null,
        TimeSpan? posterOffset = null,
        long maxFrameBytes = 16 * 1024 * 1024)
    {
        var options = new FilesOptions
        {
            Video = new VideoOptions
            {
                FfmpegPath = ffmpegPath,
                Timeout = timeout ?? TimeSpan.FromSeconds(30),
                PosterOffset = posterOffset ?? TimeSpan.FromSeconds(1),
                MaxFrameBytes = maxFrameBytes,
            },
        };
        return new FfmpegVideoPosterGenerator(Options.Create(options), _storage, resolver, NullLogger<FfmpegVideoPosterGenerator>.Instance);
    }

    private string Video(string folder, string name = "clip.mp4")
    {
        var directory = Path.Combine(_scratch, folder);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, [0, 0, 0, 24, 0x66, 0x74, 0x79, 0x70]);
        return path;
    }

    private static string InputOf(FakeFfmpeg fake)
    {
        var arguments = fake.ReceivedArguments.ToList();
        var index = arguments.IndexOf("-i");
        index.ShouldBeGreaterThanOrEqualTo(0);
        return arguments[index + 1];
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>How many variables the fake sees when it is started with a cleared environment and nothing added back.</summary>
    private static async Task<int> ClearedEnvironmentBaselineAsync(FakeFfmpeg fake)
    {
        var startInfo = new ProcessStartInfo(fake.Path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList = { "-version" },
        };
        startInfo.Environment.Clear();
        using var process = Process.Start(startInfo)!;
        process.StandardInput.Close();
        await Task.WhenAll(process.StandardOutput.ReadToEndAsync(Cancel), process.StandardError.ReadToEndAsync(Cancel));
        await process.WaitForExitAsync(Cancel);
        return fake.EnvironmentVariableCount;
    }

    /// <summary>The running processes started from this fake's own folder (its folder name is a fresh GUID, so no other test's fake counts).</summary>
    private static int CountRunning(FakeFfmpeg fake)
    {
        var folder = Path.GetFileName(Path.GetDirectoryName(fake.Path))!;
        var count = 0;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(fake.Path)))
        {
            using (process)
            {
                try
                {
                    if (!process.HasExited && process.MainModule?.FileName?.Contains(folder, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        count++;
                    }
                }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Exited while it was looked at, or not ours to inspect.
                }
            }
        }

        return count;
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(15))
            {
                throw new TimeoutException("The condition did not become true in 15 seconds.");
            }

            await Task.Delay(50, Cancel);
        }
    }

    private async Task AssertPosterAsync(string ffmpeg, string video, string contentType)
    {
        var generator = Generator(ffmpeg, new FixedResolver(video), timeout: TimeSpan.FromSeconds(60));

        await using var poster = await generator.CreatePosterAsync(StorageKey, contentType, Cancel);

        var bytes = ReadAll(poster.ShouldNotBeNull());
        bytes.Take(PngSignature.Length).ShouldBe(PngSignature, contentType);
        using var bitmap = SKBitmap.Decode(bytes).ShouldNotBeNull(contentType);
        bitmap.Width.ShouldBeInRange(1, 1280, contentType);
        bitmap.Height.ShouldBeInRange(1, 1280, contentType);
        bitmap.Width.ShouldBe(1280, contentType);
        bitmap.Height.ShouldBe(720, contentType);
    }

    private static async Task EncodeAsync(string ffmpeg, string output, string encoder)
    {
        (await TryEncodeAsync(ffmpeg, output, encoder)).ShouldBeTrue($"ffmpeg could not make the {encoder} fixture");
    }

    /// <summary>Makes a 3 s 1920x1080 test pattern with <paramref name="encoder"/>; false when this ffmpeg build cannot.</summary>
    private static async Task<bool> TryEncodeAsync(string ffmpeg, string output, string encoder)
    {
        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=duration=3:size=1920x1080:rate=25",
            "-c:v", encoder, "-b:v", "2M", "-y", output,
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        process.StandardInput.Close();
        await Task.WhenAll(process.StandardOutput.ReadToEndAsync(Cancel), process.StandardError.ReadToEndAsync(Cancel));
        await process.WaitForExitAsync(Cancel);
        return process.ExitCode == 0 && File.Exists(output) && new FileInfo(output).Length > 0;
    }

    /// <summary>Answers every key with <paramref name="localPath"/>, or "no local path" (the copy fallback) when it is null.</summary>
    private sealed class FixedResolver(string? localPath) : ILocalFilePathResolver
    {
        public int Calls { get; private set; }

        public bool TryGetPath(string storageKey, out string path)
        {
            Calls++;
            path = localPath ?? string.Empty;
            return localPath is not null;
        }
    }

    private sealed class InMemoryStorage : IFileStorage
    {
        public Dictionary<string, byte[]> Blobs { get; } = [];

        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            Blobs.TryGetValue(key, out var bytes)
                ? Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))
                : throw new FileNotFoundException("No blob.", key);

        public Task WriteAsync(string key, Stream content, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task MoveAsync(string fromKey, string toKey, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => throw new NotSupportedException();

        public IAsyncEnumerable<string> ListOlderThanAsync(string prefix, DateTimeOffset cutoff, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<int> PurgePartialsAsync(DateTimeOffset cutoff, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
