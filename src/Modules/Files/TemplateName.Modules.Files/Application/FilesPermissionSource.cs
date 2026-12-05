using TemplateName.Application.Common.Identity;

namespace TemplateName.Modules.Files.Application;

/// <summary>
/// Declares the permissions of the Files module. The Auth module's seeder syncs every registered permission source into its
/// permission table; this module never references the Auth module.
/// </summary>
internal sealed class FilesPermissionSource : IPermissionSource
{
    private const string ModuleName = "files";

    private static readonly PermissionDefinition[] All =
    [
        Define(FilesPermissions.View, "View all files", "List every user's files and read their details."),
        Define(FilesPermissions.Delete, "Delete any file", "Delete a file another user uploaded."),
    ];

    public IReadOnlyCollection<PermissionDefinition> Permissions => All;

    private static PermissionDefinition Define(string code, string name, string description) =>
        new(code, ModuleName, name, description);
}
