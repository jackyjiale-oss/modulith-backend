using Microsoft.EntityFrameworkCore;
using TemplateName.Infrastructure.Common.Outbox;
using TemplateName.Infrastructure.Common.Persistence;
using TemplateName.Modules.Files.Application.Abstractions;

namespace TemplateName.Modules.Files.Infrastructure.Persistence;

/// <summary>The Files module's write model and outbox, in schema <c>files</c>.</summary>
internal sealed class FilesDbContext(DbContextOptions<FilesDbContext> options) : DbContext(options), IUnitOfWork
{
    internal const string Schema = "files";

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        => configurationBuilder.ApplyDefaultConventions();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(FilesDbContext).Assembly);
        modelBuilder.ApplyOutbox();
        modelBuilder.ApplySoftDeleteQueryFilters();
    }
}
