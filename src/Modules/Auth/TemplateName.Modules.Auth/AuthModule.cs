using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using TemplateName.Application.Common.Identity;
using TemplateName.Application.Common.Localization;
using TemplateName.Application.Common.Messaging;
using TemplateName.Infrastructure.Common.Http;
using TemplateName.Infrastructure.Common.Jobs;
using TemplateName.Infrastructure.Common.Outbox;
using TemplateName.Infrastructure.Common.Persistence;
using TemplateName.Modules.Auth.Application;
using TemplateName.Modules.Auth.Application.Abstractions;
using TemplateName.Modules.Auth.Application.Admin;
using TemplateName.Modules.Auth.Application.Admin.Roles;
using TemplateName.Modules.Auth.Application.Admin.Users;
using TemplateName.Modules.Auth.Application.Authentication;
using TemplateName.Modules.Auth.Application.Mfa;
using TemplateName.Modules.Auth.Application.Phone;
using TemplateName.Modules.Auth.Application.PhoneSignIn;
using TemplateName.Modules.Auth.Application.Passwords;
using TemplateName.Modules.Auth.Application.StepUp;
using TemplateName.Modules.Auth.Application.Verification;
using TemplateName.Modules.Auth.Contracts.Users;
using TemplateName.Modules.Auth.Endpoints;
using TemplateName.Modules.Auth.Infrastructure.Authorization;
using TemplateName.Modules.Auth.Infrastructure.Contracts;
using TemplateName.Modules.Auth.Infrastructure.DataProtection;
using TemplateName.Modules.Auth.Infrastructure.External;
using TemplateName.Modules.Auth.Infrastructure.Observability;
using TemplateName.Modules.Auth.Infrastructure.Persistence;
using TemplateName.Modules.Auth.Infrastructure.Retention;
using TemplateName.Modules.Auth.Infrastructure.Security;
using TemplateName.Modules.Auth.Infrastructure.Tokens;
using TemplateName.Modules.Auth.Resources;

namespace TemplateName.Modules.Auth;

/// <summary>The Auth module's entry point: the host registers its services and maps its endpoints.</summary>
public static class AuthModule
{
    /// <summary>The Data Protection application name when <c>Auth:DataProtection:ApplicationName</c> is not set.</summary>
    private const string DefaultDataProtectionApplicationName = "TemplateName";

    /// <summary>
    /// Registers the module's context (schema <c>auth</c>), outbox, handlers and validators, repositories, audit writer, the user
    /// administration's SuperAdmin rules and reset-link issuer, the sign-in success path (<c>SessionStarter</c>), the role administration's cache invalidator, the contact directory other modules call (<c>IUserContactDirectory</c> from the Contracts project), error messages
    /// (<c>AuthErrorMessages</c>), the link and verification settings <c>Auth:Links</c> and <c>Auth:Verification</c>, the sign-in settings
    /// <c>Auth:RefreshToken</c> and <c>Auth:Lockout</c>, the counters of the <c>TemplateName.Auth</c> meter (added to OpenTelemetry), the
    /// access tokens with the JWT bearer handler as the default authentication scheme, the permission checker with its cache, the
    /// permission source and the seeder, two-step verification (<c>Auth:Mfa</c>, the TOTP secret protector, the MFA repositories,
    /// the factor verifier, the recovery-code issuer and the MFA change effects), step-up (<c>Auth:StepUp</c> and its policy),
    /// social login's configuration (<c>Auth:External</c>, the provider catalog and the <c>oidc-discovery</c> and <c>facebook-graph</c> HTTP clients)
    /// and proof verification (the ID token verifier, the nonce replay guard and <c>IExternalIdentityVerifier</c>),
    /// the retention of time-bound rows (<c>Auth:Retention</c>) with the seven recurring cleanup jobs that enforce it, and the Data Protection
    /// key ring stored in <c>auth.DataProtectionKeys</c>, wrapped with the certificate of <c>Auth:DataProtection</c>, which the host
    /// refuses to start without outside Development and Testing (<c>KeyRingStartupCheck</c>). Call it after
    /// <c>AddInfrastructureCommon</c> and before <c>AddApplicationDecorators</c>.
    /// </summary>
    public static IServiceCollection AddAuthModule(this IServiceCollection services, IConfiguration configuration)
    {
        var assembly = typeof(AuthModule).Assembly;

        services.AddModuleDbContext<AuthDbContext>(AuthDbContext.Schema);

        // Hosted services start in registration order, so the host refuses an unusable key ring before this module's outbox dispatcher,
        // the signing key provider and the later modules' background workers start. The recurring job scheduler is registered earlier, by
        // AddInfrastructureCommon, and its first tick may run before the check throws; those jobs (the cleanups among them) do not use
        // Data Protection. The migrate mode never starts the host, so it never runs the check.
        services.AddSingleton<IKeyRingReader, DbKeyRingReader>();
        services.AddHostedService<KeyRingStartupCheck>();
        services.AddOutbox<AuthDbContext>(assembly);
        services.AddApplicationHandlers(assembly);
        services.AddErrorMessages<AuthErrorMessages>();

        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IRoleRepository, RoleRepository>();
        services.AddScoped<IPermissionRepository, PermissionRepository>();
        services.AddScoped<ISessionRepository, SessionRepository>();
        services.AddScoped<IVerificationCodeRepository, VerificationCodeRepository>();
        services.AddScoped<IAuthAuditWriter, AuthAuditWriter>();
        services.AddScoped<IUnitOfWork>(serviceProvider => serviceProvider.GetRequiredService<AuthDbContext>());
        services.AddScoped<SuperAdminRules>();
        services.AddScoped<PermissionGrantRules>();
        services.AddScoped<RolePermissionCacheInvalidator>();
        services.AddScoped<PasswordResetLinkIssuer>();
        services.AddScoped<SessionStarter>();
        services.AddScoped<IUserContactDirectory, UserContactDirectory>();
        services.AddScoped<IUserSessionDirectory, UserSessionDirectory>();

        services.AddHttpContextAccessor();
        services.AddScoped<IClientContext, HttpClientContext>();

        services.AddOptions<PasswordOptions>()
            .Bind(configuration.GetSection(PasswordOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        AddPasswordHashing(services);
        services.AddSingleton<ISecureTokenService, SecureTokenService>();
        services.AddExternalHttpClient(HibpBreachedPasswordChecker.HttpClientName, ResiliencePipelines.Hibp);
        services.AddSingleton<IBreachedPasswordChecker, HibpBreachedPasswordChecker>();

        services.AddOptions<LinksOptions>()
            .Bind(configuration.GetSection(LinksOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddOptions<VerificationOptions>()
            .Bind(configuration.GetSection(VerificationOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddOptions<RefreshTokenOptions>()
            .Bind(configuration.GetSection(RefreshTokenOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddOptions<LockoutOptions>()
            .Bind(configuration.GetSection(LockoutOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // The counters; the meter is added to OpenTelemetry, which exports it whenever the host exports metrics (OTLP configured).
        services.AddSingleton<IAuthMetrics, AuthMetrics>();
        services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddMeter(AuthMetrics.MeterName));

        AddAccessTokens(services, configuration);
        AddPermissions(services, configuration);
        AddMfa(services, configuration);
        AddExternalLogin(services, configuration);
        AddPhone(services, configuration);
        AddRetention(services, configuration);

        // One key ring for every instance, so an outbox event protected by one instance can be read by another (ADR 0017).
        var applicationName = configuration["Auth:DataProtection:ApplicationName"] is { Length: > 0 } configuredName
            ? configuredName
            : DefaultDataProtectionApplicationName;
        var keyRingCertificates = KeyRingCertificates.Load(configuration);
        services.AddSingleton(keyRingCertificates);
        var dataProtection = services.AddDataProtection()
            .SetApplicationName(applicationName)
            .PersistKeysToDbContext<AuthDbContext>();
        KeyRingCertificates.Protect(dataProtection, keyRingCertificates);
        KeyRingCertificates.RequireCertificateToCreateKeys(dataProtection, keyRingCertificates);

        return services;
    }

    /// <summary>
    /// Seeds the module in one transaction: the system roles (<c>SuperAdmin</c>, <c>Admin</c>, <c>User</c>); the permissions every
    /// registered <c>IPermissionSource</c> declares (new ones inserted, names and descriptions updated, undeclared ones deprecated, never
    /// deleted; an invalid definition fails the run); every non-deprecated permission for <c>SuperAdmin</c> on each run; the permissions
    /// flagged <c>AdminDefault</c> for <c>Admin</c> when the role is created and, later, each such code in the run that first inserts it
    /// (never again, so an administrator's removal sticks); and, when <c>Auth:Seed:AdminEmail</c> and <c>Auth:Seed:AdminPassword</c> are
    /// both set and no user has that email, a confirmed <c>SuperAdmin</c> user. Idempotent. The host calls it after the migration step
    /// when <c>Auth:Seed:RunOnStartup</c> is on; the test harness calls it after each database reset.
    /// </summary>
    /// <exception cref="InvalidOperationException">A permission definition or an <c>Auth:Seed</c> setting is invalid.</exception>
    public static async Task SeedAuthModuleAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AuthSeeder>().SeedAsync(cancellationToken);
    }

    /// <summary>
    /// Maps the module's endpoints; <paramref name="app"/> is the host's <c>/api/v1</c> group. The self-service routes live in its
    /// <c>auth</c> group: <c>POST auth/register</c>, <c>POST auth/email/confirm</c>, <c>POST auth/email/resend-confirmation</c>,
    /// <c>POST auth/login</c>, <c>POST auth/token/refresh</c>, <c>POST auth/step-up</c>, <c>GET auth/me</c>, <c>PUT auth/me</c>,
    /// <c>GET auth/sessions</c>, <c>DELETE auth/sessions/{id}</c>, <c>POST auth/logout</c>, <c>POST auth/logout-all</c>,
    /// <c>POST auth/password/forgot</c>, <c>POST auth/password/reset</c> and <c>POST auth/password/change</c>; its <c>auth/mfa</c> group:
    /// <c>POST auth/mfa/verify</c>, <c>POST auth/mfa/totp/setup</c>, <c>POST auth/mfa/totp/confirm</c>, <c>GET auth/mfa/methods</c>,
    /// <c>DELETE auth/mfa/methods/{id}</c> and <c>POST auth/mfa/recovery-codes/regenerate</c>; the trusted devices,
    /// <c>GET auth/trusted-devices</c> and <c>DELETE auth/trusted-devices/{id}</c>; and its <c>auth/external</c> group (social login):
    /// <c>GET auth/external/providers</c> and <c>POST auth/external/{provider}/login</c>. The user administration
    /// routes live in its <c>admin/auth/users</c> group, each behind its permission: <c>GET</c> (list) and <c>POST</c> (create) on the
    /// group, <c>GET admin/auth/users/{id}</c>, <c>POST .../{id}/lock</c>, <c>/unlock</c>, <c>/force-password-reset</c>,
    /// <c>/revoke-sessions</c>, <c>/reset-mfa</c> and <c>PUT .../{id}/roles</c>. The role administration lives in <c>admin/auth/roles</c> (<c>GET</c> list and
    /// <c>POST</c> on the group, <c>GET</c>, <c>PUT</c> and <c>DELETE .../{id}</c>, <c>PUT .../{id}/permissions</c>), the permission list in
    /// <c>GET admin/auth/permissions</c> and the audit log in <c>GET admin/auth/audit-logs</c>, each behind its permission.
    /// </summary>
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapSelfServiceEndpoints();
        app.MapAdminUserEndpoints();
        app.MapAdminRoleEndpoints();
        return app.MapAdminAuditLogEndpoints();
    }

    /// <summary>Maps the module's endpoints that live at fixed root paths, outside <c>/api/v1</c>: <c>GET /.well-known/jwks.json</c>.</summary>
    public static IEndpointRouteBuilder MapAuthWellKnownEndpoints(this IEndpointRouteBuilder app)
    {
        return app.MapJwksEndpoints();
    }

    /// <summary>
    /// Registers <c>Auth:Jwt</c> (validated on start, including every key and, outside Development and Testing, that a key exists), the
    /// signing keys, the access token issuer and the JWT bearer handler as the default scheme (Ruling R4), whose parameters come from
    /// <see cref="JwtValidation"/> with the application's <see cref="TimeProvider"/> and <c>MapInboundClaims = false</c>.
    /// </summary>
    internal static void AddAccessTokens(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate<IHostEnvironment>(
                (options, environment) => options.SigningKeys.Count > 0 || SigningKeyProvider.AllowsEphemeralKey(environment),
                SigningKeyProvider.MissingKeysMessage)
            .ValidateOnStart();
        services.AddSingleton<SigningKeyProvider>();
        services.AddSingleton<ISigningKeyProvider>(serviceProvider => serviceProvider.GetRequiredService<SigningKeyProvider>());
        // Built when the host starts (after the options are validated), so the keys load and an ephemeral key is logged at start.
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<SigningKeyProvider>());
        services.AddSingleton<IAccessTokenIssuer, AccessTokenIssuer>();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtOptions>, ISigningKeyProvider, TimeProvider>((bearer, jwt, keys, timeProvider) =>
            {
                bearer.MapInboundClaims = false;
                bearer.TokenValidationParameters = JwtValidation.CreateParameters(jwt.Value, keys, timeProvider);
            });
    }

    /// <summary>
    /// Registers two-step verification: <c>Auth:Mfa</c> (validated on start), the TOTP secret protector with its own Data Protection
    /// purpose (a singleton over the module's key ring, plan decision D4), the repositories of the methods, recovery codes,
    /// challenges and trusted devices, the factor verifier, the recovery-code issuer and the effects every MFA change has on the stamp
    /// and the sessions, and step-up: <c>Auth:StepUp</c> (validated on start) and the <see cref="StepUpPolicy"/> sensitive handlers check.
    /// </summary>
    internal static void AddMfa(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MfaOptions>()
            .Bind(configuration.GetSection(MfaOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IMfaSecretProtector, DataProtectionMfaSecretProtector>();
        services.AddScoped<IMfaMethodRepository, MfaMethodRepository>();
        services.AddScoped<IRecoveryCodeRepository, RecoveryCodeRepository>();
        services.AddScoped<IMfaChallengeRepository, MfaChallengeRepository>();
        services.AddScoped<ITrustedDeviceRepository, TrustedDeviceRepository>();
        services.AddScoped<MfaFactorVerifier>();
        services.AddScoped<RecoveryCodeIssuer>();
        services.AddScoped<MfaChangeEffects>();
        services.AddScoped<PhoneChangeEffects>();
        services.AddScoped<PhoneCodeBudget>();
        services.AddScoped<PhoneSignInGate>();

        services.AddOptions<StepUpOptions>()
            .Bind(configuration.GetSection(StepUpOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddScoped<StepUpPolicy>();
    }

    /// <summary>
    /// Registers social login's configuration: <c>Auth:External</c> (<c>AllowSignUp</c>, <c>MaxTokenAge</c> and the providers), validated on
    /// start by data annotations and by <see cref="ExternalLoginOptionsValidator"/> (only enabled providers are checked; a message names the key,
    /// never a value), the <see cref="IExternalProviderCatalog"/> built from it, the two named HTTP clients, <c>oidc-discovery</c> and
    /// <c>facebook-graph</c>, each behind a resilience pipeline of the same name, and the proof verification: <see cref="OidcIdTokenVerifier"/>,
    /// <see cref="FacebookAccessTokenVerifier"/> (Facebook's access tokens, through Graph), the <see cref="IExternalProofReplayGuard"/> (the bounded in-process <see cref="ExternalNonceGate"/>, then <see cref="HybridCache"/>, registered by <see cref="AddPermissions"/>) and the
    /// <see cref="IExternalIdentityVerifier"/> in front of both.
    /// </summary>
    internal static void AddExternalLogin(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ExternalLoginOptions>, ExternalLoginOptionsValidator>());
        services.AddOptions<ExternalLoginOptions>()
            .Bind(configuration.GetSection(ExternalLoginOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IExternalProviderCatalog, ExternalProviderCatalog>();

        // A pipeline name that is not built in starts from the external-default values and needs no other code (ADR 0029).
        services.AddExternalHttpClient(ExternalHttpClients.OidcDiscovery, ExternalHttpClients.OidcDiscovery);
        services.AddExternalHttpClient(ExternalHttpClients.FacebookGraph, ExternalHttpClients.FacebookGraph);

        // Singletons: the OIDC verifier keeps one metadata and key cache per provider for the life of the process.
        services.AddSingleton<OidcIdTokenVerifier>();
        services.AddSingleton<FacebookAccessTokenVerifier>();
        services.AddSingleton(serviceProvider => new ExternalNonceGate(serviceProvider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IExternalProofReplayGuard, HybridCacheExternalProofReplayGuard>();
        services.AddSingleton<IExternalIdentityVerifier, ExternalIdentityVerifier>();
    }

    /// <summary>
    /// Registers the phone number routes' settings, <c>Auth:Phone</c> (validated on start: the limits' ranges and every allowed region
    /// must be one the number metadata knows), and the repository of the phone verification codes.
    /// </summary>
    internal static void AddPhone(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PhoneOptions>()
            .Bind(configuration.GetSection(PhoneOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddScoped<IPhoneVerificationCodeRepository, PhoneVerificationCodeRepository>();
    }

    /// <summary>
    /// Registers the password hasher (PBKDF2-HMAC-SHA512, ADR 0014) with the work factor of <see cref="Pbkdf2PasswordHasher.IterationCount"/>,
    /// which is a constant and not a setting. A hash made with a lower count still verifies and is rehashed at the next sign-in.
    /// </summary>
    internal static void AddPasswordHashing(IServiceCollection services)
    {
        services.Configure<Microsoft.AspNetCore.Identity.PasswordHasherOptions>(
            options => options.IterationCount = Pbkdf2PasswordHasher.IterationCount);
        services.AddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
    }

    /// <summary>
    /// Registers <c>Auth:Retention</c> (validated on start: a negative value is refused) and the seven recurring cleanup jobs that delete what
    /// it covers: <c>AuthVerificationCodesCleanup</c> and <c>AuthMfaChallengesCleanup</c> hourly, <c>AuthRefreshTokensCleanup</c>,
    /// <c>AuthSessionsCleanup</c>, <c>AuthTrustedDevicesCleanup</c>, <c>AuthPhoneVerificationCodesCleanup</c> and <c>AuthAuditLogsCleanup</c>
    /// daily (the last is off until
    /// <c>Auth:Retention:AuditLogs</c> is set), and <c>PhoneRetentionCheck</c>, a start-up warning when the phone routes are on and the
    /// phone code cleanup is off or longer than a week. Requires <c>AddInfrastructureCommon</c>, which registers the scheduler and the batch
    /// settings.
    /// </summary>
    internal static void AddRetention(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AuthRetentionOptions>()
            .Bind(configuration.GetSection(AuthRetentionOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddRecurringJob<VerificationCodesCleanupJob>();
        services.AddRecurringJob<RefreshTokensCleanupJob>();
        services.AddRecurringJob<UserSessionsCleanupJob>();
        services.AddRecurringJob<MfaChallengesCleanupJob>();
        services.AddRecurringJob<TrustedDevicesCleanupJob>();
        services.AddRecurringJob<AuditLogsCleanupJob>();
        services.AddRecurringJob<PhoneVerificationCodesCleanupJob>();
        services.AddHostedService<PhoneRetentionCheck>();
    }

    /// <summary>
    /// Registers the module's permission source (Ruling R2), the permission checker, reader and cache (one singleton for
    /// <c>IPermissionChecker</c>, <c>IPermissionReader</c> and <c>IPermissionCache</c>) on <see cref="HybridCache"/> (in memory, whose
    /// clock is the application's <see cref="TimeProvider"/>, with Redis as its second level when the host adds it), and the seeder with
    /// <c>Auth:Seed</c>.
    /// </summary>
    internal static void AddPermissions(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPermissionSource, AuthPermissionSource>());

        // In memory, with Redis as the second level when the host adds it (Caching:Provider = redis, ADR 0027). The local entries live in
        // the shared IMemoryCache, which expires them by its own clock; give it the application's, so cache lifetimes follow TimeProvider
        // like everything else (and tests can move it).
        services.AddHybridCache();
        services.AddOptions<MemoryCacheOptions>()
            .Configure<TimeProvider>((options, timeProvider) => options.Clock = new TimeProviderCacheClock(timeProvider));
        services.AddSingleton<PermissionChecker>();
        services.AddSingleton<IPermissionChecker>(serviceProvider => serviceProvider.GetRequiredService<PermissionChecker>());
        services.AddSingleton<IPermissionCache>(serviceProvider => serviceProvider.GetRequiredService<PermissionChecker>());
        services.AddSingleton<IPermissionReader>(serviceProvider => serviceProvider.GetRequiredService<PermissionChecker>());

        services.AddOptions<SeedOptions>().Bind(configuration.GetSection(SeedOptions.SectionName));
        services.AddScoped<PermissionSynchronizer>();
        services.AddScoped<AuthSeeder>();
    }
}
