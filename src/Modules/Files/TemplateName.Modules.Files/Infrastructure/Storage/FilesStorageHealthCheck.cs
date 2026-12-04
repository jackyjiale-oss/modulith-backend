using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TemplateName.Modules.Files.Application;

namespace TemplateName.Modules.Files.Infrastructure.Storage;

/// <summary>
/// The readiness check <c>files-storage</c>: the storage root (<c>Files:Local:RootPath</c>, resolved as <see cref="LocalFileStorage"/>
/// resolves it) must exist and take a probe file (created and deleted), else the check is <see cref="HealthStatus.Unhealthy"/> and
/// <c>/health/ready</c> answers 503. It never creates the root: a missing one means a volume that is not mounted. Its description never
/// names the path (the cause, path included, is the attached exception, which only the logs see).
/// </summary>
internal sealed class FilesStorageHealthCheck(IOptions<FilesOptions> options, IHostEnvironment environment) : IHealthCheck
{
    internal const string Name = "files-storage";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var root = options.Value.ResolveRootPath(environment.ContentRootPath, FilesStorageStartupCheck.IsDevelopmentOrTesting(environment));
        return Task.FromResult(Evaluate(root, writeProbe: null));
    }

    /// <summary>
    /// The health of <paramref name="root"/>. <paramref name="writeProbe"/> creates and deletes a file in the root and throws when it
    /// cannot; the default is the real probe, a parameter only so a test can simulate a folder the process may not write to.
    /// </summary>
    internal static HealthCheckResult Evaluate(string? root, Action<string>? writeProbe)
    {
        if (root is null || !Path.IsPathFullyQualified(root))
        {
            return HealthCheckResult.Unhealthy("The file storage root is not configured as an absolute path.");
        }

        if (!Directory.Exists(root))
        {
            return HealthCheckResult.Unhealthy("The file storage root does not exist.");
        }

        try
        {
            (writeProbe ?? FilesStorageStartupCheck.Probe)(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return HealthCheckResult.Unhealthy("The file storage root is not writable.", exception);
        }

        return HealthCheckResult.Healthy("The file storage root is writable.");
    }
}
