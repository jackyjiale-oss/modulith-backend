using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TemplateName.Application.Common.Identity;
using TemplateName.Application.Common.Localization;
using TemplateName.Application.Common.Messaging;
using TemplateName.Infrastructure.Common.Outbox;
using TemplateName.Infrastructure.Common.Persistence;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Infrastructure.Persistence;
using TemplateName.Modules.Files.Resources;

namespace TemplateName.Modules.Files;

/// <summary>The Files module's entry point: the host registers its services and maps its endpoints.</summary>
public static class FilesModule
{
    /// <summary>
    /// Registers the module's context (schema <c>files</c>), outbox, handlers and validators, repository, error messages
    /// (<c>FilesErrorMessages</c>), permission source and unit of work. Call it after <c>AddInfrastructureCommon</c> and before
    /// <c>AddApplicationDecorators</c>.
    /// </summary>
    public static IServiceCollection AddFilesModule(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var assembly = typeof(FilesModule).Assembly;

        services.AddModuleDbContext<FilesDbContext>(FilesDbContext.Schema);
        services.AddOutbox<FilesDbContext>(assembly);
        services.AddApplicationHandlers(assembly);
        services.AddErrorMessages<FilesErrorMessages>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPermissionSource, FilesPermissionSource>());

        services.AddScoped<IFileObjectRepository, FileObjectRepository>();
        services.AddScoped<IUnitOfWork>(serviceProvider => serviceProvider.GetRequiredService<FilesDbContext>());

        return services;
    }

    /// <summary>Maps the module's endpoints; <paramref name="app"/> is the host's <c>/api/v1</c> group. Nothing is mapped yet.</summary>
    public static IEndpointRouteBuilder MapFilesEndpoints(this IEndpointRouteBuilder app) => app;
}
