using System.Reflection;
using TemplateName.Application.Common.Identity;
using TemplateName.Modules.Files.Application;

namespace TemplateName.UnitTests.Files;

public sealed class FilesPermissionSourceTests
{
    [Fact]
    public void FilesPermissionSource_declares_the_view_and_delete_permissions()
    {
        IPermissionSource source = new FilesPermissionSource();

        source.Permissions.Select(permission => permission.Code).ShouldBe(
            ["files.files.view", "files.files.delete"],
            ignoreOrder: true);
        source.Permissions.ShouldAllBe(permission => permission.Module == "files");
        source.Permissions.ShouldAllBe(permission => !permission.AdminDefault);
        source.Permissions.ShouldAllBe(permission =>
            !string.IsNullOrWhiteSpace(permission.Name) && !string.IsNullOrWhiteSpace(permission.Description));
    }

    [Fact]
    public void FilesPermissionSource_declares_every_FilesPermissions_constant()
    {
        var declared = typeof(FilesPermissions)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!);

        new FilesPermissionSource().Permissions.Select(permission => permission.Code).ShouldBe(declared, ignoreOrder: true);
    }
}
