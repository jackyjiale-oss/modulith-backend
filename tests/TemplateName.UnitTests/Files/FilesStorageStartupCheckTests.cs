using Microsoft.Extensions.Hosting;
using TemplateName.Modules.Files.Infrastructure;
using TemplateName.Modules.Files.Infrastructure.Storage;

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
        var check = new FilesStorageStartupCheck(Microsoft.Extensions.Options.Options.Create(Configured(null)), Environment(environment));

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
        var check = new FilesStorageStartupCheck(Microsoft.Extensions.Options.Options.Create(Configured(_root)), Environment("Production", _contentRoot));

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
