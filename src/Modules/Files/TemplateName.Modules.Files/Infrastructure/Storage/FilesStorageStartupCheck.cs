using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TemplateName.Modules.Files.Application;

namespace TemplateName.Modules.Files.Infrastructure.Storage;

/// <summary>
/// Refuses to start the host when the local storage root is not usable (<c>Files:Local:RootPath</c>): outside Development and Testing it
/// must be set, absolute, outside the content root (the IIS deploy mirrors the publish folder over the site, so a store inside it would be
/// erased) and writable, which a probe (create and delete a file) proves. In Development and Testing it refuses nothing, and when the root is
/// unset it creates the folder under the system temp path that the root then falls back to, so readiness (<c>files-storage</c>) holds from
/// the first start; a configured root is never created, and a default root it cannot create is logged as a warning, not a failure. A hosted service, so the <c>migrate</c> mode, which builds the host and never starts
/// it, is not subject to it (the rule of ADR 0042).
/// </summary>
/// <remarks><c>developmentRootPath</c> replaces the built-in default root in tests only; the container leaves it at its default.</remarks>
internal sealed partial class FilesStorageStartupCheck(
    IOptions<FilesOptions> options,
    IHostEnvironment environment,
    ILogger<FilesStorageStartupCheck> logger,
    string? developmentRootPath = null) : IHostedService
{
    internal const string TestingEnvironmentName = "Testing";

    private const string Setting = FilesOptions.SectionName + ":Local:RootPath";
    private const string Documentation = "docs/services/api.md, section Files";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        EnsureDevelopmentRoot(options.Value, IsDevelopmentOrTesting(environment), logger, developmentRootPath);

        var failure = Validate(options.Value, environment.ContentRootPath, IsDevelopmentOrTesting(environment));
        if (failure is not null)
        {
            throw new InvalidOperationException(failure);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Whether <paramref name="environment"/> may keep its files in a temp folder (Development and Testing only).</summary>
    internal static bool IsDevelopmentOrTesting(IHostEnvironment environment) =>
        environment.IsDevelopment() || environment.IsEnvironment(TestingEnvironmentName);

    /// <summary>
    /// Creates the built-in development root (<see cref="FilesOptions.DevelopmentRootPath"/>, or <paramref name="developmentRootPath"/> in a
    /// test) when, and only when, the environment is Development or Testing, <c>Files:Local:RootPath</c> is unset and the folder does not
    /// exist. Returns the folder it created, else <see langword="null"/>. A configured root is the operator's and is never created. A folder
    /// it cannot create (a locked-down or read-only temp path) is logged as a warning and never stops the host: uploads and the
    /// <c>files-storage</c> readiness check then fail until it exists, as they did before this step existed.
    /// </summary>
    internal static string? EnsureDevelopmentRoot(FilesOptions options, bool isDevelopmentOrTesting, ILogger logger, string? developmentRootPath = null)
    {
        if (!isDevelopmentOrTesting || !string.IsNullOrWhiteSpace(options.Local.RootPath))
        {
            return null;
        }

        var root = developmentRootPath ?? FilesOptions.DevelopmentRootPath();
        if (Directory.Exists(root))
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(root);
            return root;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            LogDevelopmentRootNotCreated(logger, exception, root);
            return null;
        }
    }

    /// <summary>
    /// The reason the storage root cannot be used, or <see langword="null"/> when it can (always, in Development and Testing).
    /// <paramref name="writeProbe"/> creates and deletes a file in the root and throws when it cannot; the default is the real probe, a
    /// parameter only so a test can simulate a folder the process may not write to.
    /// </summary>
    internal static string? Validate(
        FilesOptions options,
        string contentRootPath,
        bool isDevelopmentOrTesting,
        Action<string>? writeProbe = null)
    {
        if (isDevelopmentOrTesting)
        {
            return null;
        }

        var configured = options.ResolveRootPath(contentRootPath, isDevelopmentOrTesting: false);
        if (configured is null)
        {
            return $"{Setting} is not configured: outside Development and Testing the files need an absolute folder outside the site that the "
                + $"deployment owns ({Documentation}).";
        }

        if (!Path.IsPathFullyQualified(configured))
        {
            return $"{Setting} '{configured}' is not an absolute path: use a full path such as /var/lib/app/files or D:\\AppData\\files ({Documentation}).";
        }

        var root = Normalise(configured);
        var content = Normalise(contentRootPath);
        if (Overlaps(root, content))
        {
            return $"{Setting} '{root}' overlaps the content root '{content}': a deploy replaces the site folder and would erase the stored files; "
                + $"use a folder outside it ({Documentation}).";
        }

        if (!Directory.Exists(root))
        {
            return $"{Setting} '{root}' does not exist: create the folder (or mount the volume) and let the application's identity write to it ({Documentation}).";
        }

        try
        {
            (writeProbe ?? Probe)(root);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return $"{Setting} '{root}' is not writable by the application ({exception.GetType().Name}): grant its identity write access ({Documentation}).";
        }

        return null;
    }

    /// <summary>Creates and deletes a file in <paramref name="root"/>, so a read-only share or a missing permission surfaces at start.</summary>
    internal static void Probe(string root)
    {
        var path = Path.Combine(root, ".write-probe-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path, [0]);
        File.Delete(path);
    }

    private static string Normalise(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>Whether one folder is the other or inside it, in either direction (a sibling with a common name prefix is neither).</summary>
    private static bool Overlaps(string first, string second) => IsSameOrInside(first, second) || IsSameOrInside(second, first);

    private static bool IsSameOrInside(string path, string folder)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(path, folder, comparison)
            || path.StartsWith(folder + Path.DirectorySeparatorChar, comparison)
            || path.StartsWith(folder + Path.AltDirectorySeparatorChar, comparison);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The default development storage root {RootPath} could not be created; uploads and /health/ready will fail until it exists")]
    private static partial void LogDevelopmentRootNotCreated(ILogger logger, Exception exception, string rootPath);
}
