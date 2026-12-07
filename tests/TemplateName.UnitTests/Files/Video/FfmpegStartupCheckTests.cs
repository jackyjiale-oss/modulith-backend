using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Infrastructure.Video;
using TemplateName.UnitTests.Application;

namespace TemplateName.UnitTests.Files.Video;

/// <summary>
/// The startup check of <c>Files:Video:FfmpegPath</c> against the fake ffmpeg (tests/TemplateName.Tests.FakeFfmpeg): nothing while the path
/// is empty, a refusal naming the setting when the file is missing or does not answer <c>-version</c> with exit code 0 in time.
/// </summary>
public sealed class FfmpegStartupCheckTests
{
    private const string Setting = "Files:Video:FfmpegPath";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private RecordingLogger<FfmpegStartupCheck> Logger { get; } = new();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Does_nothing_while_the_path_is_empty(string? path)
    {
        await Check(path).StartAsync(Cancel);

        Logger.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_missing_file_throws_and_names_the_setting()
    {
        var missing = Path.Combine(Path.GetTempPath(), "Template Name Ffmpeg Missing", Guid.NewGuid().ToString("N"), "ffmpeg");

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(missing).StartAsync(Cancel));

        exception.Message.ShouldContain(Setting);
    }

    [Fact]
    public async Task A_folder_instead_of_a_file_throws_and_names_the_setting()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(Path.GetTempPath()).StartAsync(Cancel));

        exception.Message.ShouldContain(Setting);
    }

    [Fact]
    public async Task A_program_that_exits_non_zero_for_version_throws_with_a_short_message()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.VersionExitsNonZero);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(fake.Path).StartAsync(Cancel));

        exception.Message.ShouldContain(Setting);
        exception.Message.ShouldContain("exit code 5");
        exception.Message.ShouldContain("simulated broken program");
        fake.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task A_program_that_does_not_answer_in_time_throws_and_is_stopped()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.VersionSleeps);

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => Check(fake.Path, timeout: TimeSpan.FromMilliseconds(500)).StartAsync(Cancel));

        exception.Message.ShouldContain(Setting);
        exception.Message.ShouldContain("did not answer");
    }

    [Fact]
    public async Task A_file_that_cannot_be_started_throws_and_names_the_setting()
    {
        // A text file is not a program: starting it fails on every platform (no execute bit, or not an executable image).
        var file = Path.Combine(Path.GetTempPath(), "Template Name Ffmpeg Check " + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(file, "not a program", Cancel);
        try
        {
            var exception = await Should.ThrowAsync<InvalidOperationException>(() => Check(file).StartAsync(Cancel));

            exception.Message.ShouldContain(Setting);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_good_program_passes_and_logs_the_first_line_of_its_version()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);

        await Check(fake.Path).StartAsync(Cancel);

        fake.Runs.ShouldBe(1);
        fake.ReceivedArguments.ShouldBe(["-version"]);
        var entry = Logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Message.ShouldContain("ffmpeg version fake");
    }

    [Fact]
    public async Task The_path_is_trimmed_before_it_is_used()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);

        await Check("  " + fake.Path + "\t ").StartAsync(Cancel);

        fake.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task Stopping_does_nothing()
        => await Check(null).StopAsync(Cancel);

    private FfmpegStartupCheck Check(string? path, TimeSpan? timeout = null)
        => new(Options.Create(new FilesOptions { Video = new VideoOptions { FfmpegPath = path } }), Logger, timeout);
}
