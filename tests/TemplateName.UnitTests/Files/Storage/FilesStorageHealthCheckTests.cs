using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Infrastructure.Storage;

namespace TemplateName.UnitTests.Files.Storage;

/// <summary>The readiness check <c>files-storage</c>: the storage root must exist and take a probe file, and the answer never names the path.</summary>
public sealed class FilesStorageHealthCheckTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), "files-health-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;

    public FilesStorageHealthCheckTests()
    {
        _root = Path.Combine(_parent, "store");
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

    [Fact]
    public async Task An_existing_writable_root_is_Healthy_and_the_probe_leaves_nothing_behind()
    {
        var result = await Check(_root).CheckHealthAsync(Context(), Ct);

        result.Status.ShouldBe(HealthStatus.Healthy);
        Directory.EnumerateFileSystemEntries(_root).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_missing_root_is_Unhealthy_and_is_not_created()
    {
        var missing = Path.Combine(_parent, "missing");

        var result = await Check(missing).CheckHealthAsync(Context(), Ct);

        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldNotBeNull();
        result.Description.ShouldNotContain(_parent);
        Directory.Exists(missing).ShouldBeFalse();
    }

    [Fact]
    public void An_unwritable_root_is_Unhealthy()
    {
        var result = FilesStorageHealthCheck.Evaluate(_root, _ => throw new UnauthorizedAccessException($"Access to '{_root}' is denied."));

        result.Status.ShouldBe(HealthStatus.Unhealthy);
        result.Description.ShouldNotBeNull();
        result.Description.ShouldNotContain(_parent);
        result.Exception.ShouldBeOfType<UnauthorizedAccessException>();
    }

    [Fact]
    public void A_read_only_share_is_Unhealthy()
    {
        var result = FilesStorageHealthCheck.Evaluate(_root, _ => throw new IOException("The media is write protected."));

        result.Status.ShouldBe(HealthStatus.Unhealthy);
    }

    [Fact]
    public async Task An_unset_root_outside_Development_and_Testing_is_Unhealthy()
    {
        var check = new FilesStorageHealthCheck(Options.Create(new FilesOptions()), Environment("Production"));

        var result = await check.CheckHealthAsync(Context(), Ct);

        result.Status.ShouldBe(HealthStatus.Unhealthy);
    }

    private FilesStorageHealthCheck Check(string root) =>
        new(Options.Create(new FilesOptions { Local = new LocalStorageOptions { RootPath = root } }), Environment("Production"));

    private TestHostEnvironment Environment(string name) =>
        new() { EnvironmentName = name, ContentRootPath = Path.Combine(_parent, "site") };

    private static HealthCheckContext Context() => new()
    {
        Registration = new HealthCheckRegistration(FilesStorageHealthCheck.Name, Substitute.For<IHealthCheck>(), HealthStatus.Unhealthy, ["ready"]),
    };

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = string.Empty;

        public string ApplicationName { get; set; } = "Test";

        public string ContentRootPath { get; set; } = string.Empty;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
