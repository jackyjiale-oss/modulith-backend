using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TemplateName.Modules.Files;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Domain.Files;
using TemplateName.Modules.Files.Infrastructure.Storage;

namespace TemplateName.UnitTests.Files;

public sealed class FilesOptionsTests
{
    private const long Mebibyte = 1024 * 1024;

    [Fact]
    public void The_shipped_defaults_bind_and_validate()
    {
        var options = ShippedDefaults();

        Errors(options).ShouldBeEmpty();
    }

    [Fact]
    public void The_shipped_allowlist_is_exactly_the_agreed_one()
    {
        var options = ShippedDefaults();

        options.Kinds.Keys.ShouldBe([FileKind.Image, FileKind.Document, FileKind.Video], ignoreOrder: true);
        options.Kinds[FileKind.Image].Extensions.ShouldBe(["jpg", "png", "webp", "gif"], ignoreOrder: true);
        options.Kinds[FileKind.Document].Extensions.ShouldBe(["pdf", "docx", "xlsx", "csv", "txt"], ignoreOrder: true);
        options.Kinds[FileKind.Video].Extensions.ShouldBe(["mp4", "webm"], ignoreOrder: true);
        options.Kinds.Values.SelectMany(kind => kind.Extensions).ShouldNotContain("svg");
        options.Kinds.Values.SelectMany(kind => kind.Extensions).ShouldNotContain("html");
    }

    [Fact]
    public void The_shipped_limits_and_retentions_are_the_documented_ones()
    {
        var options = ShippedDefaults();

        options.Provider.ShouldBe("local");
        options.Kinds[FileKind.Image].MaxBytes.ShouldBe(10 * Mebibyte);
        options.Kinds[FileKind.Document].MaxBytes.ShouldBe(25 * Mebibyte);
        options.Kinds[FileKind.Video].MaxBytes.ShouldBe(500 * Mebibyte);
        options.Images.MaxPixels.ShouldBe(50_000_000);
        options.Images.ThumbnailLongEdge.ShouldBe(320);
        options.MaxBytesPerUser.ShouldBe(1024 * Mebibyte);
        options.Retention.Deleted.ShouldBe(TimeSpan.FromDays(30));
        options.Retention.Quarantined.ShouldBe(TimeSpan.FromDays(30));
        string.IsNullOrWhiteSpace(options.Local.RootPath).ShouldBeTrue("the shipped settings carry no storage root: each environment sets its own");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_kind_limit_that_is_not_positive_is_refused(long maxBytes)
    {
        var options = Valid();
        options.Kinds[FileKind.Document].MaxBytes = maxBytes;

        Errors(options).ShouldContain(error => error.Contains("Kinds:Document:MaxBytes", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_per_user_quota_that_is_not_positive_is_refused(long quota)
    {
        var options = Valid();
        options.MaxBytesPerUser = quota;

        Errors(options).ShouldContain(error => error.Contains("MaxBytesPerUser", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void An_image_pixel_cap_that_is_not_positive_is_refused(long maxPixels)
    {
        var options = Valid();
        options.Images.MaxPixels = maxPixels;

        Errors(options).ShouldContain(error => error.Contains("Images:MaxPixels", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-320)]
    public void A_thumbnail_edge_that_is_not_positive_is_refused(int edge)
    {
        var options = Valid();
        options.Images.ThumbnailLongEdge = edge;

        Errors(options).ShouldContain(error => error.Contains("Images:ThumbnailLongEdge", StringComparison.Ordinal));
    }

    [Fact]
    public void Shipped_video_settings_are_off_and_have_the_documented_defaults()
    {
        var options = ShippedDefaults();

        string.IsNullOrWhiteSpace(options.Video.FfmpegPath).ShouldBeTrue("the shipped settings carry no ffmpeg path: the feature is off until an operator sets one");
        options.Video.IsEnabled.ShouldBeFalse();
        options.Video.Timeout.ShouldBe(TimeSpan.FromSeconds(30));
        options.Video.PosterOffset.ShouldBe(TimeSpan.FromSeconds(1));
        options.Video.MaxFrameBytes.ShouldBe(16_777_216);
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:05")]
    public void Video_timeout_must_be_positive(string timeout)
    {
        var options = Valid();
        options.Video.Timeout = TimeSpan.Parse(timeout, System.Globalization.CultureInfo.InvariantCulture);

        Errors(options).ShouldContain(error => error.Contains("Video:Timeout", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("00:05:00", false)]
    [InlineData("00:05:01", true)]
    [InlineData("24.20:31:23", true)]
    public void Video_timeout_has_a_ceiling_of_five_minutes(string timeout, bool refused)
    {
        var options = Valid();
        options.Video.Timeout = TimeSpan.Parse(timeout, System.Globalization.CultureInfo.InvariantCulture);

        var message = Errors(options).FirstOrDefault(error => error.Contains("Video:Timeout", StringComparison.Ordinal));

        (message is not null).ShouldBe(refused);
        if (refused)
        {
            message.ShouldNotBeNull().ShouldContain("00:05:00");
        }
    }

    [Fact]
    public void Video_poster_offset_may_be_zero_but_not_negative()
    {
        var options = Valid();
        options.Video.PosterOffset = TimeSpan.Zero;
        Errors(options).ShouldNotContain(error => error.Contains("Video:PosterOffset", StringComparison.Ordinal));

        options.Video.PosterOffset = TimeSpan.FromSeconds(-1);
        Errors(options).ShouldContain(error => error.Contains("Video:PosterOffset", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Video_max_frame_bytes_must_be_positive(long maxFrameBytes)
    {
        var options = Valid();
        options.Video.MaxFrameBytes = maxFrameBytes;

        Errors(options).ShouldContain(error => error.Contains("Video:MaxFrameBytes", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ffmpeg")]
    [InlineData("./ffmpeg")]
    [InlineData(@"..\ffmpeg.exe")]
    [InlineData("tools/ffmpeg")]
    public void A_relative_ffmpeg_path_is_refused(string path)
    {
        var options = Valid();
        options.Video.FfmpegPath = path;

        Errors(options).ShouldContain(error =>
            error.Contains("Video:FfmpegPath", StringComparison.Ordinal)
            && error.Contains("an absolute path to the ffmpeg program (no lookup through PATH)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void An_empty_ffmpeg_path_is_valid_and_not_enabled(string? path)
    {
        var options = Valid();
        options.Video.FfmpegPath = path;

        Errors(options).ShouldBeEmpty();
        options.Video.IsEnabled.ShouldBeFalse();
    }

    [Fact]
    public void An_absolute_ffmpeg_path_is_valid_and_enabled()
    {
        var options = Valid();
        options.Video.FfmpegPath = $"  {Path.GetFullPath(Path.Combine("tools", "ffmpeg"))}  ";

        Errors(options).ShouldBeEmpty();
        options.Video.IsEnabled.ShouldBeTrue();
    }

    [Fact]
    public void A_negative_retention_is_refused_and_zero_turns_the_cleanup_off()
    {
        var options = Valid();
        options.Retention.Deleted = TimeSpan.FromDays(-1);
        options.Retention.Quarantined = TimeSpan.Zero;

        var errors = Errors(options);

        errors.ShouldContain(error => error.Contains("Retention:Deleted", StringComparison.Ordinal));
        errors.ShouldNotContain(error => error.Contains("Retention:Quarantined", StringComparison.Ordinal));
    }

    [Fact]
    public void A_kind_without_a_section_is_refused()
    {
        var options = Valid();
        options.Kinds.Remove(FileKind.Video);

        Errors(options).ShouldContain(error => error.Contains("Kinds:Video", StringComparison.Ordinal));
    }

    [Fact]
    public void A_kind_without_extensions_is_refused()
    {
        var options = Valid();
        options.Kinds[FileKind.Image].Extensions = [];

        Errors(options).ShouldContain(error => error.Contains("Kinds:Image:Extensions", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".jpg")]
    [InlineData("JPG")]
    [InlineData("")]
    [InlineData("tar.gz")]
    [InlineData("j pg")]
    public void An_extension_that_is_not_bare_and_lower_case_is_refused(string extension)
    {
        var options = Valid();
        options.Kinds[FileKind.Image].Extensions = [extension];

        Errors(options).ShouldContain(error => error.Contains("Kinds:Image:Extensions", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("svg")]
    [InlineData("svgz")]
    [InlineData("html")]
    [InlineData("htm")]
    [InlineData("xhtml")]
    public void An_extension_that_can_run_script_in_the_browser_is_refused(string extension)
    {
        var options = Valid();
        options.Kinds[FileKind.Document].Extensions = ["pdf", extension];

        Errors(options).ShouldContain(error => error.Contains(extension, StringComparison.Ordinal));
    }

    [Fact]
    public void An_extension_listed_under_two_kinds_is_refused()
    {
        var options = Valid();
        options.Kinds[FileKind.Video].Extensions = ["mp4", "png"];

        Errors(options).ShouldContain(error => error.Contains("png", StringComparison.Ordinal));
    }

    [Fact]
    public void A_provider_other_than_local_is_refused()
    {
        var options = Valid();
        options.Provider = "s3";

        Errors(options).ShouldContain(error => error.Contains("Provider", StringComparison.Ordinal));
    }

    [Fact]
    public void A_kind_the_enum_does_not_define_is_ignored_by_binding()
    {
        var options = Bind(new Dictionary<string, string?>(Defaults()) { ["Files:Kinds:Audio:MaxBytes"] = "1" });

        options.Kinds.Keys.ShouldNotContain((FileKind)0);
        Errors(options).ShouldBeEmpty();
    }

    [Fact]
    public void Registration_refuses_invalid_settings_when_the_options_are_read()
    {
        var settings = new Dictionary<string, string?>(Defaults()) { ["Files:MaxBytesPerUser"] = "0" };
        using var provider = Register(settings);

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IOptions<FilesOptions>>().Value);
    }

    [Fact]
    public void Registration_binds_valid_settings_and_adds_the_storage_check()
    {
        var services = new ServiceCollection();
        FilesModule.AddStorage(services, new ConfigurationBuilder().AddInMemoryCollection(Defaults()).Build());
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<FilesOptions>>().Value.MaxBytesPerUser.ShouldBe(1024 * Mebibyte);
        services.ShouldContain(descriptor =>
            descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType == typeof(FilesStorageStartupCheck));
    }

    [Fact]
    public void An_unset_root_resolves_to_a_folder_under_the_temp_path_in_Development_and_Testing()
    {
        var options = Valid();

        var root = options.ResolveRootPath(Path.Combine(Path.GetTempPath(), "content"), isDevelopmentOrTesting: true);

        root.ShouldNotBeNull();
        Path.IsPathFullyQualified(root).ShouldBeTrue();
        root.ShouldStartWith(Path.GetFullPath(Path.GetTempPath()), Case.Insensitive);
        string.Equals(root, FilesOptions.DevelopmentRootPath(), StringComparison.OrdinalIgnoreCase).ShouldBeTrue();
    }

    [Fact]
    public void An_unset_root_stays_unset_elsewhere()
    {
        Valid().ResolveRootPath("/content", isDevelopmentOrTesting: false).ShouldBeNull();
    }

    [Fact]
    public void A_configured_absolute_root_is_returned_normalised()
    {
        var options = Valid();
        var configured = Path.Combine(Path.GetTempPath(), "files-a", "..", "files-b");
        options.Local.RootPath = configured;

        options.ResolveRootPath("/content", isDevelopmentOrTesting: false).ShouldBe(Path.GetFullPath(configured));
    }

    [Fact]
    public void A_relative_root_is_resolved_against_the_content_root_in_Development_only()
    {
        var content = Path.Combine(Path.GetTempPath(), "content-root");
        var options = Valid();
        options.Local.RootPath = "files";

        options.ResolveRootPath(content, isDevelopmentOrTesting: true).ShouldBe(Path.GetFullPath(Path.Combine(content, "files")));
        options.ResolveRootPath(content, isDevelopmentOrTesting: false).ShouldBe("files");
    }

    private static FilesOptions Valid() => Bind(Defaults());

    private static FilesOptions Bind(IReadOnlyDictionary<string, string?> settings)
    {
        var options = new FilesOptions();
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build().GetSection(FilesOptions.SectionName).Bind(options);
        return options;
    }

    private static IReadOnlyDictionary<string, string?> Defaults() => new Dictionary<string, string?>
    {
        ["Files:Provider"] = "local",
        ["Files:Kinds:Image:Extensions:0"] = "jpg",
        ["Files:Kinds:Image:Extensions:1"] = "png",
        ["Files:Kinds:Image:MaxBytes"] = (10 * Mebibyte).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Files:Kinds:Document:Extensions:0"] = "pdf",
        ["Files:Kinds:Document:MaxBytes"] = (25 * Mebibyte).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Files:Kinds:Video:Extensions:0"] = "mp4",
        ["Files:Kinds:Video:MaxBytes"] = (500 * Mebibyte).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Files:Images:MaxPixels"] = "50000000",
        ["Files:Images:ThumbnailLongEdge"] = "320",
        ["Files:MaxBytesPerUser"] = (1024 * Mebibyte).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Files:Retention:Deleted"] = "30.00:00:00",
        ["Files:Retention:Quarantined"] = "30.00:00:00",
        ["Files:Video:FfmpegPath"] = "",
        ["Files:Video:Timeout"] = "00:00:30",
        ["Files:Video:PosterOffset"] = "00:00:01",
        ["Files:Video:MaxFrameBytes"] = "16777216",
    };

    private static ServiceProvider Register(IReadOnlyDictionary<string, string?> settings)
    {
        var services = new ServiceCollection();
        FilesModule.AddStorage(services, new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        return services.BuildServiceProvider();
    }

    private static List<string> Errors(FilesOptions options) =>
        options.Validate(new ValidationContext(options)).Select(result => result.ErrorMessage ?? string.Empty).ToList();

    /// <summary>The Files section of the host's own appsettings.json, as the host binds it.</summary>
    private static FilesOptions ShippedDefaults()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src", "Host")))
        {
            directory = directory.Parent;
        }

        directory.ShouldNotBeNull("the repository root was not found above the test output");
        var file = Directory.GetFiles(Path.Combine(directory.FullName, "src", "Host"), "appsettings.json", SearchOption.AllDirectories)
            .Single(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));

        var options = new FilesOptions();
        new ConfigurationBuilder().AddJsonFile(file, optional: false).Build().GetSection(FilesOptions.SectionName).Bind(options);
        return options;
    }
}
