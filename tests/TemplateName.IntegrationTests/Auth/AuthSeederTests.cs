using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TemplateName.Application.Common.Identity;
using TemplateName.IntegrationTests.Infrastructure;
using TemplateName.Modules.Audit.Application;
using TemplateName.Modules.Auth;
using TemplateName.Modules.Auth.Application;
using TemplateName.Modules.Auth.Application.Abstractions;
using TemplateName.Modules.Auth.Domain.Roles;
using TemplateName.Modules.Auth.Domain.Users;
using TemplateName.Modules.Auth.Infrastructure.Persistence;
//#if (files)
using TemplateName.Modules.Files.Application;
//#endif
//#if (notifications)
using TemplateName.Modules.Notifications.Application;
//#endif
//#if (includeSample)
using TemplateName.Modules.Sample.Application;
//#endif

namespace TemplateName.IntegrationTests.Auth;

public sealed class AuthSeederTests(IntegrationTestWebAppFactory factory) : IntegrationTestBase(factory)
{
    private const string AdminEmailKey = "Auth:Seed:AdminEmail";
    private const string AdminPasswordKey = "Auth:Seed:AdminPassword";
    private const string AdminPassword = "correct horse battery staple";

    private static readonly PermissionDefinition Widget = new("test.widget.view", "test", "View widgets", "Read widgets.");

    private static readonly PermissionDefinition FlaggedWidget = new("test.widget.edit", "test", "Edit widgets", "Change widgets.", AdminDefault: true);

    // Spelled out, not read from the source: what a new installation's Admin role holds from the Auth module.
    private static readonly string[] AuthAdminDefaults =
    [
        "auth.user.view",
        "auth.user.create",
        "auth.user.lock",
        "auth.user.reset_password",
        "auth.user.revoke_sessions",
        "auth.user.reset_mfa",
        "auth.role.view",
        "auth.permission.view",
        "auth.audit.view",
    ];

    // The Auth defaults plus the other modules' permissions flagged AdminDefault.
    //#if (notifications)
    // The two Notifications permissions are flagged AdminDefault too.
    //#endif
    // The Audit permission is not: it reads every audited module's data, so only SuperAdmin holds it by default.
    private static readonly string[] AdminDefaults =
    [
        .. AuthAdminDefaults,
        //#if (notifications)
        NotificationsPermissions.DeliveryView,
        NotificationsPermissions.DeliveryRetry,
        //#endif
    ];

    private readonly List<AsyncServiceScope> _scopes = [];

    /// <summary>The codes the modules declare: those of every module (through their <c>IPermissionSource</c>).</summary>
    private static IEnumerable<string> ModuleCodes => new IPermissionSource[]
        {
            new AuthPermissionSource(),
            //#if (includeSample)
            new SamplePermissionSource(),
            //#endif
            //#if (files)
            new FilesPermissionSource(),
            //#endif
            //#if (notifications)
            new NotificationsPermissionSource(),
            //#endif
            new AuditPermissionSource(),
        }
        .SelectMany(source => source.Permissions)
        .Select(permission => permission.Code);

    [Fact]
    public async Task Seeding_twice_is_idempotent()
    {
        var first = await SnapshotAsync();

        await Factory.Services.SeedAuthModuleAsync(Ct);

        var second = await SnapshotAsync();
        second.ShouldBe(first);
        (await GrantedCodesAsync(SystemRoles.SuperAdmin)).ShouldBe(ModuleCodes, ignoreOrder: true);
        (await GrantedCodesAsync(SystemRoles.Admin)).ShouldBe(AdminDefaults, ignoreOrder: true);
        (await GrantedCodesAsync(SystemRoles.User)).ShouldBeEmpty();
        var roles = await Context().Set<Role>().ToListAsync(Ct);
        roles.Select(role => role.Name).ShouldBe([SystemRoles.SuperAdmin, SystemRoles.Admin, SystemRoles.User], ignoreOrder: true);
        roles.ShouldAllBe(role => role.IsSystem);
        var permissions = await Context().Set<Permission>().ToListAsync(Ct);
        permissions.Select(permission => permission.Code).ShouldBe(ModuleCodes, ignoreOrder: true);
        permissions.ShouldAllBe(permission => !permission.IsDeprecated && permission.Code.StartsWith(permission.Module + ".", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SuperAdmin_receives_every_permission_including_new_ones_on_the_next_run()
    {
        Factory.PermissionSource.Declare(Widget);

        await Factory.Services.SeedAuthModuleAsync(Ct);

        (await GrantedCodesAsync(SystemRoles.SuperAdmin)).ShouldBe([.. ModuleCodes, Widget.Code], ignoreOrder: true);
        (await GrantedCodesAsync(SystemRoles.Admin)).ShouldBe(AdminDefaults, ignoreOrder: true);
        (await GrantedCodesAsync(SystemRoles.User)).ShouldBeEmpty();
        var widget = await PermissionAsync(Widget.Code);
        widget.Module.ShouldBe("test");
        widget.Name.ShouldBe("View widgets");
        widget.Description.ShouldBe("Read widgets.");

        // A changed name and description are updated in place.
        Factory.PermissionSource.Declare(Widget with { Name = "Browse widgets", Description = "List and read widgets." });
        await Factory.Services.SeedAuthModuleAsync(Ct);

        var renamed = await PermissionAsync(Widget.Code);
        renamed.Id.ShouldBe(widget.Id);
        renamed.Name.ShouldBe("Browse widgets");
        renamed.Description.ShouldBe("List and read widgets.");
    }

    [Fact]
    public async Task Admin_defaults_are_not_overwritten_after_manual_changes()
    {
        var scope = NewScope();
        var admin = (await scope.GetRequiredService<IRoleRepository>().GetByNormalizedNameAsync("ADMIN", Ct)).ShouldNotBeNull();
        var userView = await PermissionAsync(AuthPermissions.UserView);
        admin.SetPermissions([userView.Id]).IsSuccess.ShouldBeTrue();
        await scope.GetRequiredService<IUnitOfWork>().SaveChangesAsync(Ct);

        await Factory.Services.SeedAuthModuleAsync(Ct);

        (await GrantedCodesAsync(SystemRoles.Admin)).ShouldBe([AuthPermissions.UserView]);
    }

    [Fact]
    public async Task Auth_admin_defaults_are_unchanged()
    {
        // The Admin role holds exactly the nine Auth permissions: the eight it always held and auth.user.reset_mfa (plan 4, D17); nothing else.
        var admin = await GrantedCodesAsync(SystemRoles.Admin);

        admin.Where(code => code.StartsWith("auth.", StringComparison.Ordinal)).ShouldBe(AuthAdminDefaults, ignoreOrder: true);
        admin.ShouldNotContain(AuthPermissions.UserAssignRoles);
        admin.ShouldNotContain(AuthPermissions.RoleManage);

        // The only additions are the other modules' flagged permissions (Audit flags none).
        //#if (includeSample)
        // Sample flags none either.
        //#endif
        //#if (notifications)
        // Notifications flags two.
        //#endif
        admin.Where(code => !code.StartsWith("auth.", StringComparison.Ordinal)).ShouldBe(
            [
                //#if (notifications)
                NotificationsPermissions.DeliveryView,
                NotificationsPermissions.DeliveryRetry,
                //#endif
            ],
            ignoreOrder: true);
        admin.ShouldNotContain(AuditPermissions.TrailsView);
        (await GrantedCodesAsync(SystemRoles.User)).ShouldBeEmpty();
        (await GrantedCodesAsync(SystemRoles.SuperAdmin)).ShouldBe(ModuleCodes, ignoreOrder: true);
    }

    //#if (notifications)
    [Fact]
    public async Task Notifications_permissions_are_declared_and_held_by_admin_and_super_admin()
    {
        foreach (var code in new[] { NotificationsPermissions.DeliveryView, NotificationsPermissions.DeliveryRetry })
        {
            var permission = await PermissionAsync(code);
            permission.Module.ShouldBe("notifications");
            permission.IsDeprecated.ShouldBeFalse();
            (await GrantedCodesAsync(SystemRoles.Admin)).ShouldContain(code);
            (await GrantedCodesAsync(SystemRoles.SuperAdmin)).ShouldContain(code);
            (await GrantedCodesAsync(SystemRoles.User)).ShouldNotContain(code);
        }
    }

    //#endif
    [Fact]
    public async Task Admin_receives_flagged_permission_when_first_declared_but_not_after_removal()
    {
        // A flagged and an unflagged code appear in one run: Admin, which already exists, gets only the flagged one.
        Factory.PermissionSource.Declare(FlaggedWidget, Widget);
        await Factory.Services.SeedAuthModuleAsync(Ct);

        var admin = await GrantedCodesAsync(SystemRoles.Admin);
        admin.ShouldBe([.. AdminDefaults, FlaggedWidget.Code], ignoreOrder: true);
        admin.ShouldNotContain(Widget.Code);
        (await GrantedCodesAsync(SystemRoles.SuperAdmin)).ShouldBe([.. ModuleCodes, FlaggedWidget.Code, Widget.Code], ignoreOrder: true);

        // An administrator takes the flagged permission away; later runs, with the code still declared, never give it back.
        await RemoveFromAdminAsync(FlaggedWidget.Code);

        await Factory.Services.SeedAuthModuleAsync(Ct);
        await Factory.Services.SeedAuthModuleAsync(Ct);

        (await GrantedCodesAsync(SystemRoles.Admin)).ShouldBe(AdminDefaults, ignoreOrder: true);
        (await GrantedCodesAsync(SystemRoles.SuperAdmin)).ShouldContain(FlaggedWidget.Code);
    }

    [Fact]
    public async Task A_new_admin_role_starts_with_every_flagged_permission()
    {
        // The first start: no role, no permission. The Admin role created in the run that inserts the codes gets all flagged ones.
        await Factory.ResetDatabasesAsync(Ct);
        Factory.PermissionSource.Declare(FlaggedWidget, Widget);

        await Factory.Services.SeedAuthModuleAsync(Ct);

        (await GrantedCodesAsync(SystemRoles.Admin)).ShouldBe([.. AdminDefaults, FlaggedWidget.Code], ignoreOrder: true);
        (await GrantedCodesAsync(SystemRoles.SuperAdmin)).ShouldBe([.. ModuleCodes, FlaggedWidget.Code, Widget.Code], ignoreOrder: true);
        (await GrantedCodesAsync(SystemRoles.User)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_flagged_permission_declared_again_after_being_deprecated_is_not_given_to_admin_again()
    {
        Factory.PermissionSource.Declare(FlaggedWidget);
        await Factory.Services.SeedAuthModuleAsync(Ct);
        await RemoveFromAdminAsync(FlaggedWidget.Code);

        // Withdrawn, then declared again: the code is not inserted again, so Admin does not get it back.
        Factory.PermissionSource.Reset();
        await Factory.Services.SeedAuthModuleAsync(Ct);
        (await PermissionAsync(FlaggedWidget.Code)).IsDeprecated.ShouldBeTrue();
        Factory.PermissionSource.Declare(FlaggedWidget);
        await Factory.Services.SeedAuthModuleAsync(Ct);

        (await PermissionAsync(FlaggedWidget.Code)).IsDeprecated.ShouldBeFalse();
        (await GrantedCodesAsync(SystemRoles.Admin)).ShouldBe(AdminDefaults, ignoreOrder: true);
        (await GrantedCodesAsync(SystemRoles.SuperAdmin)).ShouldContain(FlaggedWidget.Code);
    }

    [Fact]
    public async Task Admin_keeps_the_grants_it_holds_when_a_flagged_permission_is_added()
    {
        // The grants an administrator chose stay: the new code is added to them, not instead of them.
        var userView = await PermissionAsync(AuthPermissions.UserView);
        var scope = NewScope();
        var role = (await scope.GetRequiredService<IRoleRepository>().GetByNormalizedNameAsync("ADMIN", Ct)).ShouldNotBeNull();
        role.SetPermissions([userView.Id]).IsSuccess.ShouldBeTrue();
        await scope.GetRequiredService<IUnitOfWork>().SaveChangesAsync(Ct);

        Factory.PermissionSource.Declare(FlaggedWidget);
        await Factory.Services.SeedAuthModuleAsync(Ct);

        (await GrantedCodesAsync(SystemRoles.Admin)).ShouldBe([AuthPermissions.UserView, FlaggedWidget.Code], ignoreOrder: true);
    }

    [Fact]
    public async Task Removed_permission_is_marked_deprecated_not_deleted()
    {
        Factory.PermissionSource.Declare(Widget);
        await Factory.Services.SeedAuthModuleAsync(Ct);
        var widget = await PermissionAsync(Widget.Code);
        var adminId = await GrantToAdminAsync(widget.Id);
        var user = await CreateUserAsync(adminId);

        Factory.PermissionSource.Reset();
        await Factory.Services.SeedAuthModuleAsync(Ct);

        var deprecated = await PermissionAsync(Widget.Code);
        deprecated.Id.ShouldBe(widget.Id);
        deprecated.IsDeprecated.ShouldBeTrue();
        (await GrantedCodesAsync(SystemRoles.SuperAdmin)).ShouldNotContain(Widget.Code);
        (await GrantedCodesAsync(SystemRoles.Admin)).ShouldContain(Widget.Code);

        // The grant stays readable, but a deprecated permission is never granted.
        var checker = NewScope().GetRequiredService<IPermissionChecker>();
        (await checker.HasPermissionAsync(user.Id, Widget.Code, Ct)).ShouldBeFalse();
        (await checker.HasPermissionAsync(user.Id, AuthPermissions.UserView, Ct)).ShouldBeTrue();

        // Declared again, it comes back.
        Factory.PermissionSource.Declare(Widget);
        await Factory.Services.SeedAuthModuleAsync(Ct);

        (await PermissionAsync(Widget.Code)).IsDeprecated.ShouldBeFalse();
        (await GrantedCodesAsync(SystemRoles.SuperAdmin)).ShouldContain(Widget.Code);
    }

    [Fact]
    public async Task Invalid_permission_definition_fails_the_seed_naming_the_code_and_changes_nothing()
    {
        var before = await SnapshotAsync();
        Factory.PermissionSource.Declare(Widget, Widget with { Code = "Test.Widget.Edit" });

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => Factory.Services.SeedAuthModuleAsync(Ct));

        exception.Message.ShouldContain("'Test.Widget.Edit'");
        (await SnapshotAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task Admin_account_is_seeded_only_when_both_settings_exist()
    {
        await SeedWithSettingsAsync(("admin@localhost.test", null));
        await SeedWithSettingsAsync((null, AdminPassword));
        await SeedWithSettingsAsync(("admin@localhost.test", "   "));
        (await Context().Set<User>().IgnoreQueryFilters().CountAsync(Ct)).ShouldBe(0);

        await SeedWithSettingsAsync(("admin@localhost.test", AdminPassword));

        (await Context().Set<User>().IgnoreQueryFilters().CountAsync(Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task Seeded_admin_can_be_found_by_normalized_email_and_is_confirmed()
    {
        await SeedWithSettingsAsync(("  Admin@Localhost.Test ", AdminPassword));

        var scope = NewScope();
        var admin = (await scope.GetRequiredService<IUserRepository>().GetByNormalizedEmailAsync("ADMIN@LOCALHOST.TEST", Ct)).ShouldNotBeNull();
        admin.Email.ShouldBe("Admin@Localhost.Test");
        admin.EmailConfirmed.ShouldBeTrue();
        admin.Status.ShouldBe(UserStatus.Active);
        admin.EnsureCanSignIn().IsSuccess.ShouldBeTrue();
        var superAdmin = (await scope.GetRequiredService<IRoleRepository>().GetByNormalizedNameAsync("SUPERADMIN", Ct)).ShouldNotBeNull();
        admin.Roles.ShouldHaveSingleItem().RoleId.ShouldBe(superAdmin.Id);
        var hash = admin.PasswordHash.ShouldNotBeNull();
        hash.ShouldNotContain(AdminPassword);
        scope.GetRequiredService<IPasswordHasher>().Verify(hash, AdminPassword).ShouldNotBe(PasswordVerification.Failed);
        (await scope.GetRequiredService<IPermissionChecker>().HasPermissionAsync(admin.Id, AuthPermissions.RoleManage, Ct)).ShouldBeTrue();

        // Another spelling of the same address finds the existing account: nothing is added or changed.
        await SeedWithSettingsAsync(("admin@LOCALHOST.test", "another password of enough length"));

        var users = await Context().Set<User>().IgnoreQueryFilters().ToListAsync(Ct);
        users.ShouldHaveSingleItem().PasswordHash.ShouldBe(hash);
    }

    [Fact]
    public async Task Soft_deleted_seeded_admin_is_never_re_created()
    {
        await SeedWithSettingsAsync(("admin@localhost.test", AdminPassword));
        var deleteContext = Context();
        var admin = await deleteContext.Set<User>().SingleAsync(user => user.NormalizedEmail == "ADMIN@LOCALHOST.TEST", Ct);
        deleteContext.Remove(admin);
        await deleteContext.SaveChangesAsync(Ct);
        var before = await SnapshotAsync();

        await SeedWithSettingsAsync(("Admin@Localhost.Test", AdminPassword));

        var users = await Context().Set<User>().IgnoreQueryFilters()
            .Where(user => user.NormalizedEmail == "ADMIN@LOCALHOST.TEST")
            .ToListAsync(Ct);
        users.ShouldHaveSingleItem().Id.ShouldBe(admin.Id);
        users[0].IsDeleted.ShouldBeTrue();
        (await Context().Set<User>().CountAsync(Ct)).ShouldBe(0);
        (await SnapshotAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task Too_short_admin_password_fails_the_seed_without_echoing_it()
    {
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => SeedWithSettingsAsync(("admin@localhost.test", "too-short")));

        exception.Message.ShouldContain(AdminPasswordKey);
        exception.Message.ShouldNotContain("too-short");
        (await Context().Set<User>().IgnoreQueryFilters().CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Host_seeds_on_startup_when_run_on_startup_is_set()
    {
        await using var host = Factory.WithWebHostBuilder(builder => builder
            .UseSetting("Auth:Seed:RunOnStartup", "true")
            .UseSetting(AdminEmailKey, "startup@localhost.test")
            .UseSetting(AdminPasswordKey, AdminPassword));

        _ = host.Services;

        var admin = await Context().Set<User>().SingleOrDefaultAsync(user => user.NormalizedEmail == "STARTUP@LOCALHOST.TEST", Ct);
        admin.ShouldNotBeNull().EmailConfirmed.ShouldBeTrue();
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var scope in _scopes)
        {
            await scope.DisposeAsync();
        }

        await base.DisposeAsync();
    }

    private async Task SeedWithSettingsAsync((string? Email, string? Password) settings)
    {
        await using var host = Factory.WithWebHostBuilder(builder =>
        {
            if (settings.Email is not null)
            {
                builder.UseSetting(AdminEmailKey, settings.Email);
            }

            if (settings.Password is not null)
            {
                builder.UseSetting(AdminPasswordKey, settings.Password);
            }
        });

        await host.Services.SeedAuthModuleAsync(Ct);
    }

    private async Task<List<string>> SnapshotAsync()
    {
        var context = Context();
        var permissions = await context.Set<Permission>().AsNoTracking().OrderBy(permission => permission.Code)
            .Select(permission => $"permission {permission.Id} {permission.Code} {permission.Module} {permission.Name} {permission.Description} {permission.IsDeprecated}")
            .ToListAsync(Ct);
        var roles = await context.Set<Role>().AsNoTracking().Include(role => role.Permissions).OrderBy(role => role.Name).ToListAsync(Ct);
        var users = await context.Set<User>().IgnoreQueryFilters().CountAsync(Ct);

        return
        [
            .. permissions,
            .. roles.Select(role =>
                $"role {role.Id} {role.Name} {role.IsSystem} {string.Join(',', role.Permissions.Select(grant => grant.PermissionId).Order())}"),
            $"users {users}",
        ];
    }

    private async Task<List<string>> GrantedCodesAsync(string roleName)
    {
        var context = Context();
        var grantee = await context.Set<Role>().AsNoTracking().Include(role => role.Permissions).SingleAsync(role => role.Name == roleName, Ct);
        var permissionIds = grantee.Permissions.Select(grant => grant.PermissionId).ToList();
        return await context.Set<Permission>()
            .Where(permission => permissionIds.Contains(permission.Id))
            .Select(permission => permission.Code)
            .ToListAsync(Ct);
    }

    private Task<Permission> PermissionAsync(string code)
        => Context().Set<Permission>().AsNoTracking().SingleAsync(permission => permission.Code == code, Ct);

    private async Task RemoveFromAdminAsync(string code)
    {
        var permission = await PermissionAsync(code);
        var scope = NewScope();
        var admin = (await scope.GetRequiredService<IRoleRepository>().GetByNormalizedNameAsync("ADMIN", Ct)).ShouldNotBeNull();
        admin.SetPermissions([.. admin.Permissions.Select(grant => grant.PermissionId).Where(id => id != permission.Id)]).IsSuccess.ShouldBeTrue();
        await scope.GetRequiredService<IUnitOfWork>().SaveChangesAsync(Ct);
    }

    private async Task<Guid> GrantToAdminAsync(Guid permissionId)
    {
        var scope = NewScope();
        var admin = (await scope.GetRequiredService<IRoleRepository>().GetByNormalizedNameAsync("ADMIN", Ct)).ShouldNotBeNull();
        admin.SetPermissions([.. admin.Permissions.Select(grant => grant.PermissionId), permissionId]).IsSuccess.ShouldBeTrue();
        await scope.GetRequiredService<IUnitOfWork>().SaveChangesAsync(Ct);
        return admin.Id;
    }

    private async Task<User> CreateUserAsync(Guid roleId)
    {
        var now = Factory.Time.GetUtcNow();
        var user = User.Register($"{Guid.NewGuid():N}@example.com", "Test user", "en", "hash", now).Value;
        user.AssignRole(roleId, assignedBy: null, now);
        var context = Context();
        context.Add(user);
        await context.SaveChangesAsync(Ct);
        return user;
    }

    private AuthDbContext Context() => NewScope().GetRequiredService<AuthDbContext>();

    private IServiceProvider NewScope()
    {
        var scope = Factory.Services.CreateAsyncScope();
        _scopes.Add(scope);
        return scope.ServiceProvider;
    }
}
