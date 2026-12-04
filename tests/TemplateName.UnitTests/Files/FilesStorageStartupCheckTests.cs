using Microsoft.Extensions.Hosting;
using TemplateName.Modules.Files.Application;
using Microsoft.Extensions.Logging;
using TemplateName.Modules.Files.Infrastructure.Storage;
using TemplateName.UnitTests.Application;

namespace TemplateName.UnitTests.Files;

public sealed class FilesStorageStartupCheckTests : IDisposable
{
    private const string Setting = "Files:Local:RootPath";

    private readonly string _parent = Path.Combine(Path.GetTempPath(), "files-check-" + Guid.NewGuid().ToString("N"));
    private readonly string _contentRoot;
    private readonly string _root;

    public FilesStorageStartupCheckTests()
    {
        _contentRoot = Path.Combine(_parent, "site");
        _root = Path.Combine(_parent, "store");
        Directory.CreateDirectory(_contentRoot);
        Directory.CreateDirectory(_root);
    }

    private RecordingLogger<FilesStorageStartupCheck> Logger { get; } = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_parent))
        {
            Directory.Delete(_parent, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_root_fails_outside_Development_and_Testing(string? root)
    {
        var message = FilesStorageStartupCheck.Validate(Configured(root), _contentRoot, isDevelopmentOrTesting: false);

        message.ShouldNotBeNull();
        message.ShouldContain(Setting);
        message.ShouldContain("not configured");
    }

    [Fact]
    public void A_relative_root_fails()
    {
        var message = FilesStorageStartupCheck.Validate(Configured("uploads"), _contentRoot, isDevelopmentOrTesting: false);

        message.ShouldNotBeNull();
        message.ShouldContain(Setting);
        message.ShouldContain("absolute");
    }

    [Fact]
    public void A_root_inside_the_content_root_fails()
    {
        var inside = Path.Combine(_contentRoot, "uploads");
        Directory.CreateDirectory(inside);

        var message = FilesStorageStartupCheck.Validate(Configured(inside), _contentRoot, isDevelopmentOrTesting: false);

        message.ShouldNotBeNull();
        message.ShouldContain("content root");
    }

    [Fact]
    public void A_root_that_is_the_content_root_fails()
    {
        var message = FilesStorageStartupCheck.Validate(Configured(_contentRoot + Path.DirectorySeparatorChar), _contentRoot, isDevelopmentOrTesting: false);

        message.ShouldNotBeNull();
        message.ShouldContain("content root");
    }

    [Fact]
    public void A_root_that_contains_the_content_root_fails()
    {
        var message = FilesStorageStartupCheck.Validate(Configured(_parent), _contentRoot, isDevelopmentOrTesting: false);

        message.ShouldNotBeNull();
        message.ShouldContain("content root");
    }

    [Fact]
    public void A_sibling_whose_name_starts_like_the_content_root_is_not_inside_it()
    {
        var sibling = _contentRoot + "-files";
        Directory.CreateDirectory(sibling);

        FilesStorageStartupCheck.Validate(Configured(sibling), _contentRoot, isDevelopmentOrTesting: false).ShouldBeNull();
    }

    [Fact]
    public void A_root_that_does_not_exist_fails()
    {
        var message = FilesStorageStartupCheck.Validate(
            Configured(Path.Combine(_parent, "nowhere")), _contentRoot, isDevelopmentOrTesting: false);

        message.ShouldNotBeNull();
        message.ShouldContain("does not exist");
    }

    [Fact]
    public void An_unwritable_root_fails_and_names_the_cause()
    {
        var message = FilesStorageStartupCheck.Validate(
            Configured(_root),
            _contentRoot,
            isDevelopmentOrTesting: false,
            writeProbe: _ => throw new UnauthorizedAccessException("Access to the path is denied."));

        message.ShouldNotBeNull();
        message.ShouldContain("not writable");
        message.ShouldContain(nameof(UnauthorizedAccessException));
    }

    [Fact]
    public void A_writable_root_outside_the_content_root_passes_and_the_probe_leaves_nothing_behind()
    {
        FilesStorageStartupCheck.Validate(Configured(_root), _contentRoot, isDevelopmentOrTesting: false).ShouldBeNull();

        Directory.EnumerateFileSystemEntries(_root).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Development", null)]
    [InlineData("Development", "")]
    [InlineData("Testing", null)]
    [InlineData("Testing", "   ")]
    public void Development_and_Testing_create_the_default_root_when_none_is_configured(string environment, string? root)
    {
        var defaultRoot = Path.Combine(_parent, "default-root");

        var created = FilesStorageStartupCheck.EnsureDevelopmentRoot(
            Configured(root), FilesStorageStartupCheck.IsDevelopmentOrTesting(Environment(environment)), Logger, defaultRoot);

        created.ShouldBe(defaultRoot);
        Directory.Exists(defaultRoot).ShouldBeTrue();
        FilesStorageStartupCheck.Validate(Configured(root), _contentRoot, isDevelopmentOrTesting: true).ShouldBeNull();
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task A_default_root_that_cannot_be_created_is_logged_and_does_not_stop_the_host(string environment)
    {
        // The default root's parent is a file, so the folder cannot be made, as with a locked-down or read-only temp path.
        var blocker = Path.Combine(_parent, "a-file");
        await File.WriteAllBytesAsync(blocker, [1], Ct);
        var defaultRoot = Path.Combine(blocker, "default-root");
        var check = new FilesStorageStartupCheck(
            Microsoft.Extensions.Options.Options.Create(Configured(null)), Environment(environment), Logger, defaultRoot);

        await Should.NotThrowAsync(() => check.StartAsync(Ct));

        Directory.Exists(defaultRoot).ShouldBeFalse();
        var warning = Logger.Entries.ShouldHaveSingleItem();
        warning.Level.ShouldBe(LogLevel.Warning);
        warning.Message.ShouldContain("could not be created");
        warning.Message.ShouldContain("/health/ready");
        Logger.Exceptions.ShouldHaveSingleItem().ShouldBeAssignableTo<IOException>();
    }

    [Fact]
    public void An_existing_default_root_is_left_as_it_is()
    {
        var defaultRoot = Path.Combine(_parent, "default-root");
        Directory.CreateDirectory(defaultRoot);
        var kept = Path.Combine(defaultRoot, "kept.bin");
        File.WriteAllBytes(kept, [1]);

        FilesStorageStartupCheck.EnsureDevelopmentRoot(Configured(null), isDevelopmentOrTesting: true, Logger, defaultRoot).ShouldBeNull();

        File.Exists(kept).ShouldBeTrue();
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void A_configured_root_that_is_missing_is_never_created_in_Development_or_Testing(string environment)
    {
        var defaultRoot = Path.Combine(_parent, "default-root");
        var configured = Path.Combine(_parent, "configured-but-missing");

        var created = FilesStorageStartupCheck.EnsureDevelopmentRoot(
            Configured(configured), FilesStorageStartupCheck.IsDevelopmentOrTesting(Environment(environment)), Logger, defaultRoot);

        created.ShouldBeNull();
        Directory.Exists(configured).ShouldBeFalse();
        Directory.Exists(defaultRoot).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Production", null)]
    [InlineData("Staging", null)]
    [InlineData("Production", "missing")]
    public void Nothing_is_created_outside_Development_and_Testing_and_the_failure_is_unchanged(string environment, string? root)
    {
        var defaultRoot = Path.Combine(_parent, "default-root");
        var configured = root is null ? null : Path.Combine(_parent, root);

        var created = FilesStorageStartupCheck.EnsureDevelopmentRoot(
            Configured(configured), FilesStorageStartupCheck.IsDevelopmentOrTesting(Environment(environment)), Logger, defaultRoot);

        created.ShouldBeNull();
        Directory.Exists(defaultRoot).ShouldBeFalse();
        var message = FilesStorageStartupCheck.Validate(Configured(configured), _contentRoot, isDevelopmentOrTesting: false);
        message.ShouldNotBeNull();
        message.ShouldContain(configured is null ? "not configured" : "does not exist");
        if (configured is not null)
        {
            Directory.Exists(configured).ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("uploads")]
    public void Development_and_Testing_never_fail(string? root)
    {
        FilesStorageStartupCheck.Validate(Configured(root), _contentRoot, isDevelopmentOrTesting: true).ShouldBeNull();
    }

    [Theory]
    [InlineData("Development", false)]
    [InlineData("Testing", false)]
    [InlineData("Production", true)]
    [InlineData("Staging", true)]
    public async Task Starting_throws_only_outside_Development_and_Testing_for_a_missing_root(string environment, bool throws)
    {
        var check = new FilesStorageStartupCheck(Microsoft.Extensions.Options.Options.Create(Configured(null)), Environment(environment), Logger);

        if (throws)
        {
            var failure = await Should.ThrowAsync<InvalidOperationException>(() => check.StartAsync(Ct));
            failure.Message.ShouldContain(Setting);
        }
        else
        {
            await Should.NotThrowAsync(() => check.StartAsync(Ct));
        }
    }

    [Fact]
    public async Task Starting_with_a_good_root_succeeds_and_stopping_does_nothing()
    {
        var check = new FilesStorageStartupCheck(Microsoft.Extensions.Options.Options.Create(Configured(_root)), Environment("Production", _contentRoot), Logger);

        await Should.NotThrowAsync(() => check.StartAsync(Ct));
        await Should.NotThrowAsync(() => check.StopAsync(Ct));
    }

    private static FilesOptions Configured(string? rootPath) => new() { Local = new LocalStorageOptions { RootPath = rootPath } };

    private IHostEnvironment Environment(string name, string? contentRoot = null) =>
        new TestHostEnvironment { EnvironmentName = name, ContentRootPath = contentRoot ?? _contentRoot };

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = string.Empty;

        public string ApplicationName { get; set; } = "Test";

        public string ContentRootPath { get; set; } = string.Empty;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
