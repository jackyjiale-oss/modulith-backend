using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TemplateName.Application.Common.Identity;
using TemplateName.Application.Common.Localization;
using TemplateName.Application.Common.Messaging;
using TemplateName.Infrastructure.Common.Jobs;
using TemplateName.Infrastructure.Common.Outbox;
using TemplateName.Infrastructure.Common.Persistence;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Application.Processing;
using TemplateName.Modules.Files.Contracts;
using TemplateName.Modules.Files.Endpoints;
using TemplateName.Modules.Files.Infrastructure.Persistence;
using TemplateName.Modules.Files.Infrastructure.Processing;
using TemplateName.Modules.Files.Infrastructure.Retention;
using TemplateName.Modules.Files.Infrastructure.Storage;
using TemplateName.Modules.Files.Infrastructure.Video;
using TemplateName.Modules.Files.Resources;

namespace TemplateName.Modules.Files;

/// <summary>The Files module's entry point: the host registers its services and maps its endpoints.</summary>
public static class FilesModule
{
    /// <summary>
    /// Registers the module's context (schema <c>files</c>), outbox, handlers and validators, repository, error messages
    /// (<c>FilesErrorMessages</c>), permission source, unit of work, storage settings (<c>Files</c>, see <see cref="AddStorage"/>), the
    /// scanner, image processor and video poster generator (<c>FfmpegVideoPosterGenerator</c> when <c>Files:Video:FfmpegPath</c> is set, else none)
    /// that the upload's outbox handler uses, <c>IFileDirectory</c> (the Contracts lookup other modules
    /// attach files through), and the daily job <c>FilesCleanup</c> (<c>FilesCleanupJob</c>), which purges deleted and quarantined files
    /// after <c>Files:Retention</c> and sweeps abandoned blobs.
    /// Call it after <c>AddInfrastructureCommon</c> and before <c>AddApplicationDecorators</c>.
    /// </summary>
    public static IServiceCollection AddFilesModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var assembly = typeof(FilesModule).Assembly;

        services.AddModuleDbContext<FilesDbContext>(FilesDbContext.Schema);
        services.AddOutbox<FilesDbContext>(assembly);
        services.AddApplicationHandlers(assembly);
        services.AddErrorMessages<FilesErrorMessages>();
        AddStorage(services, configuration);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPermissionSource, FilesPermissionSource>());

        // What other modules attach files through (the Contracts project); it reads with Dapper and never loads the aggregate.
        services.AddScoped<IFileDirectory, FileDirectory>();
        services.AddScoped<IFileObjectRepository, FileObjectRepository>();
        services.AddScoped<IUnitOfWork>(serviceProvider => serviceProvider.GetRequiredService<FilesDbContext>());

        // The outbox handler's collaborators: the default scanner reports every file clean, and a project replaces this registration to
        // plug a real one in (PassThroughFileScanner).
        services.TryAddScoped<IFileScanner, PassThroughFileScanner>();
        services.AddSingleton<IImageProcessor, ImageProcessor>();

        // Video posters come from ffmpeg when Files:Video:FfmpegPath is set and from nothing otherwise. The choice is made when the generator
        // is first resolved, so the bound options (a test's override included) decide, and a project may still register its own generator first.
        services.TryAddSingleton<IVideoPosterGenerator>(provider =>
            provider.GetRequiredService<IOptions<FilesOptions>>().Value.Video.IsEnabled
                ? ActivatorUtilities.CreateInstance<FfmpegVideoPosterGenerator>(provider)
                : new NoVideoPosterGenerator());

        services.AddRecurringJob<FilesCleanupJob>();

        return services;
    }

    /// <summary>
    /// Registers <c>Files</c> (validated on start: a missing or non-positive limit, a script-capable extension or a negative retention is
    /// refused), <c>FilesStorageStartupCheck</c>, which refuses to start the host outside Development and Testing when
    /// <c>Files:Local:RootPath</c> is missing, relative, inside the content root or not writable, <c>FfmpegStartupCheck</c>, which refuses to
    /// start it when <c>Files:Video:FfmpegPath</c> is set but is not a working ffmpeg, and the readiness check
    /// <c>files-storage</c> (<c>FilesStorageHealthCheck</c>, tagged <c>ready</c>), which fails while the root is missing or not writable.
    /// <c>IFileStorage</c> (the local file system, the only provider) and <c>ILocalFilePathResolver</c> are one singleton.
    /// </summary>
    internal static void AddStorage(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FilesOptions>()
            .Bind(configuration.GetSection(FilesOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddHostedService<FilesStorageStartupCheck>();
        services.AddHostedService<FfmpegStartupCheck>();
        services.AddHealthChecks().AddCheck<FilesStorageHealthCheck>(FilesStorageHealthCheck.Name, tags: ["ready"]);

        // One instance serves both: the storage and the resolver of the blobs' file paths.
        services.AddSingleton<LocalFileStorage>();
        services.AddSingleton<IFileStorage>(provider => provider.GetRequiredService<LocalFileStorage>());
        services.AddSingleton<ILocalFilePathResolver>(provider => provider.GetRequiredService<LocalFileStorage>());
    }

    /// <summary>Maps the module's endpoints (<c>files</c>); <paramref name="app"/> is the host's <c>/api/v1</c> group.</summary>
    public static IEndpointRouteBuilder MapFilesEndpoints(this IEndpointRouteBuilder app) => app.MapFileEndpoints();
}
