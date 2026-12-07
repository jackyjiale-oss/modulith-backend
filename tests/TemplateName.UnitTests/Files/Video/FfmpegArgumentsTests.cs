using TemplateName.Modules.Files.Infrastructure.Video;

namespace TemplateName.UnitTests.Files.Video;

/// <summary>The ffmpeg argument list measured in Task 1 of the video thumbnails plan (spec, "Measured").</summary>
public sealed class FfmpegArgumentsTests
{
    private const string Scale = "scale=w='min(1280,iw)':h='min(1280,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2";

    [Theory]
    [InlineData("video/mp4", "mov")]
    [InlineData("video/webm", "matroska")]
    public void The_whole_list_is_the_measured_one(string contentType, string demuxer)
    {
        const string InputPath = "C:\\files\\2026\\12\\clip";

        var arguments = FfmpegArguments.Build(InputPath, contentType, TimeSpan.FromSeconds(1)).ShouldNotBeNull();

        arguments.ShouldBe(
        [
            "-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file", "-ss", "1", "-f", demuxer, "-i", InputPath,
            "-frames:v", "1", "-an", "-sn", "-dn", "-vf", Scale, "-f", "image2pipe", "-c:v", "png", "pipe:1",
        ]);
    }

    [Theory]
    [InlineData("video/mp4")]
    [InlineData("video/webm")]
    public void The_whitelist_the_seek_and_the_forced_demuxer_come_before_the_input(string contentType)
    {
        var arguments = FfmpegArguments.Build("/data/clip", contentType, TimeSpan.FromSeconds(1)).ShouldNotBeNull().ToList();

        var input = arguments.IndexOf("-i");
        input.ShouldBeGreaterThan(0);
        arguments.IndexOf("-protocol_whitelist").ShouldBeInRange(0, input - 1);
        arguments[arguments.IndexOf("-protocol_whitelist") + 1].ShouldBe("file");
        arguments.IndexOf("-ss").ShouldBeInRange(0, input - 1);
        arguments.IndexOf("-f").ShouldBeInRange(0, input - 1);
    }

    [Theory]
    [InlineData(1000, "1")]
    [InlineData(500, "0.5")]
    [InlineData(0, "0")]
    [InlineData(1250, "1.25")]
    [InlineData(90_000, "90")]
    public void The_offset_is_invariant_seconds(int milliseconds, string expected)
    {
        var arguments = FfmpegArguments.Build("/data/clip", "video/mp4", TimeSpan.FromMilliseconds(milliseconds)).ShouldNotBeNull().ToList();

        arguments[arguments.IndexOf("-ss") + 1].ShouldBe(expected);
    }

    [Fact]
    public void The_offset_ignores_the_current_culture()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");

            var arguments = FfmpegArguments.Build("/data/clip", "video/mp4", TimeSpan.FromMilliseconds(500)).ShouldNotBeNull().ToList();

            arguments[arguments.IndexOf("-ss") + 1].ShouldBe("0.5");
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("video/quicktime")]
    [InlineData("application/pdf")]
    [InlineData("image/png")]
    [InlineData("")]
    [InlineData(null)]
    public void An_unsupported_type_gives_no_list(string? contentType)
    {
        FfmpegArguments.Build("/data/clip", contentType!, TimeSpan.FromSeconds(1)).ShouldBeNull();
        FfmpegArguments.IsSupported(contentType).ShouldBeFalse();
    }

    [Theory]
    [InlineData("C:\\a folder\\clip 1.mp4")]
    [InlineData("/tmp/it's here/x.mp4")]
    [InlineData("C:\\Lee Jia Le é\\vid\"éo 1.mp4")]
    public void The_path_is_one_argument_whatever_it_contains(string path)
    {
        var arguments = FfmpegArguments.Build(path, "video/mp4", TimeSpan.FromSeconds(1)).ShouldNotBeNull().ToList();

        arguments.Count.ShouldBe(24);
        arguments[arguments.IndexOf("-i") + 1].ShouldBe(path);
        arguments.Count(argument => argument == path).ShouldBe(1);
    }

    [Fact]
    public void The_scale_filter_keeps_its_single_quotes_as_they_are()
    {
        var arguments = FfmpegArguments.Build("/data/clip", "video/webm", TimeSpan.Zero).ShouldNotBeNull().ToList();

        var filter = arguments[arguments.IndexOf("-vf") + 1];
        filter.ShouldBe(Scale);
        filter.Count(character => character == '\'').ShouldBe(4);
        filter.ShouldContain("w='min(1280,iw)'");
        filter.ShouldContain("h='min(1280,ih)'");
    }

    [Fact]
    public void One_frame_without_audio_subtitles_or_data_as_png_on_standard_output()
    {
        var arguments = FfmpegArguments.Build("/data/clip", "video/mp4", TimeSpan.Zero).ShouldNotBeNull().ToList();

        arguments[arguments.IndexOf("-frames:v") + 1].ShouldBe("1");
        arguments.ShouldContain("-an");
        arguments.ShouldContain("-sn");
        arguments.ShouldContain("-dn");
        arguments[arguments.LastIndexOf("-f") + 1].ShouldBe("image2pipe");
        arguments[arguments.IndexOf("-c:v") + 1].ShouldBe("png");
        arguments[^1].ShouldBe("pipe:1");
    }
}
