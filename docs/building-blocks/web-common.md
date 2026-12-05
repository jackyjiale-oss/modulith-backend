# Web.Common (`TemplateName.Web.Common`)

## Purpose

The HTTP edge shared by the host and the module endpoints: `Result` to RFC 9457 ProblemDetails mapping with `code`, `traceId` and localized `detail` (ADR 0002, ADR 0009), the global exception handler, trace-id and security headers, CORS, rate limiting and forwarded headers, request localization, the current user, permission-based authorization, and observability (Serilog, OpenTelemetry). It also declares the access token in the OpenAPI document. It depends on SharedKernel, Application.Common, ASP.NET Core (with `Microsoft.AspNetCore.OpenApi`), Serilog and OpenTelemetry.

Code: `src/BuildingBlocks/TemplateName.Web.Common/`.

## Public types and extension methods

| Extension / type | Does |
|---|---|
| `services.AddWebCommon()` | ProblemDetails with `CustomizeProblemDetails` (below), `GlobalExceptionHandler`, `ICurrentUser` (`HttpContextCurrentUser`: `UserId` from the `sub` claim, else the name identifier, and `SessionId` from the `sid` claim, each as a `Guid` or null; `AuthTime` from the `auth_time` claim, parsed as whole Unix seconds with the invariant culture, null when absent or malformed such as `abc` or `1.5`; `AuthMethods` from the `amr` claims, one value per claim in token order, empty when absent or anonymous. All of them are read from the signed access token, so a step-up decision needs no database read), `CommonErrorMessages`, and `RouteHandlerOptions.ThrowOnBadRequest`, so malformed bodies reach the exception handler as 400 `request.malformed`. |
| `services.AddPermissionAuthorization()` | Authorization with `PermissionAuthorizationHandler` (scoped) and a **fallback policy** that requires an authenticated user, so every endpoint without its own authorization metadata is protected and an anonymous endpoint must say `.AllowAnonymous()`. Needs `AddWebCommon` (`ICurrentUser`) and an `IPermissionChecker` (the Auth module registers it). Call it together with explicit `UseAuthentication` (pipeline slot 1a, before localization) and `UseAuthorization` (slot 10, after `UseRouting`, `UseCors` and `UseRateLimiter`): when authorization services exist and the pipeline does not call `UseAuthorization`, `WebApplication` adds it ahead of `UseRouting` by itself, where no endpoint is known yet and the fallback policy answers 401 to every request. The fallback policy also covers a request that matched no endpoint, so an anonymous caller gets 401 for an unknown route too (a signed-in one gets 404). The 401 is a body-less challenge (`WWW-Authenticate: Bearer`) that `UseStatusCodePages` turns into a localized `http.401` problem. |
| `endpoint.RequirePermission(code)` | Requires an authenticated user who holds the permission `code` (`module.resource.action`, compared exactly): the endpoint gets its own policy, `RequireAuthenticatedUser()` plus one `PermissionRequirement`; there is no dynamic policy provider (decision D6, [ADR 0016](../adr/0016-server-side-permissions-with-per-user-cache.md)). The handler succeeds only when `ICurrentUser` is authenticated, has a user id and `IPermissionChecker.HasPermissionAsync` says yes; otherwise it fails closed (401 for an anonymous caller, 403 for a signed-in one), and a checker exception propagates instead of granting. Works on any `IEndpointConventionBuilder` (an endpoint or a group). |
| `options.AddBearerSecurity()` (`OpenApiSecurity`, on `OpenApiOptions`) | Declares the access token in the OpenAPI document: the security scheme `Bearer` (`OpenApiSecurity.SchemeName`; `type: http`, `scheme: bearer`, `bearerFormat: JWT`) in `components.securitySchemes`, and, through an operation transformer, the requirement `{ "Bearer": [] }` on every operation whose endpoint metadata carries authorization data (`IAuthorizeData`, which `RequirePermission` and `RequireAuthorization` add) and no `IAllowAnonymous`. An endpoint protected only by the fallback policy carries no authorization data and is not marked, so a protected module endpoint should name its permission. The host calls `AddOpenApi("v1", options => options.AddBearerSecurity())`. |
| `result.ToProblem()` | Maps a failed `Result` to a problem response: `ErrorType` → 400/404/409/401/403/503/412/413/415/500 (`PreconditionFailed` is 412, `PayloadTooLarge` 413, `UnsupportedMediaType` 415), `code` = `Error.Code`, `params` = `Error.Parameters` when there are any; a `ValidationError` becomes a validation problem with `errors`. Throws on a successful result. |
| `app.UseTraceIdHeader()` | `X-Trace-Id` on every response, including errors (written in `Response.OnStarting`). |
| `app.UseSecurityHeaders()` | The baseline security headers on every response, including errors ([list](../services/api.md#pipeline)). |
| `services.AddHttpSecurity(configuration)` | CORS default policy from `Cors:AllowedOrigins` (credentials, any header and method; `*` rejected; exposes `X-Trace-Id`, `Location`, `Retry-After`, `Idempotency-Replayed`, `ETag`), the global fixed-window rate limiter from `RateLimiting` (partition `user:{sub}` or `ip:{address}`; 429 `rate_limit.exceeded` with `Retry-After`), the named policy `RateLimitPolicies.AuthStrict` (below), and forwarded headers from `ForwardedHeaders` (`X-Forwarded-For`, `X-Forwarded-Proto`; trusted proxies only). All validated on start. Both limiters take each partition's window from `IFixedWindowLimiterFactory` (below), registered here as the in-memory default unless one is registered already. |
| `IFixedWindowLimiterFactory` | `RateLimiter Create(string policy, string partitionKey, int permitLimit, TimeSpan window)`: the fixed window of one partition of a policy. Every fixed-window policy (the `global` limiter, `auth-strict` and any a module adds) builds its partitions with `RateLimitPartition.Get(key, …)` through it, passing its own policy name, so **where the count lives is pluggable**. The default, `InMemoryFixedWindowLimiterFactory` (internal, `TryAddSingleton`), is a `FixedWindowRateLimiter` per partition with `QueueLimit = 0` and automatic replenishment, counted in memory per instance (N instances allow N × the limit); a refusal carries `Retry-After` of one window. A replacement is registered with `services.Replace` (so the order of the registrations does not matter) and creates something cheap per call: the ASP.NET Core limiter keeps one per partition key and disposes it when it has been idle. Any caller other than the ASP.NET Core middleware must acquire with `AcquireAsync`: a replacement's `AttemptAcquire` may refuse without counting, which suits the middleware (it calls `AttemptAcquire` first and `AcquireAsync` after a refusal) but would refuse every request of a caller that used only `AttemptAcquire`. |
| `RateLimitPolicies.AuthStrict` (`"auth-strict"`) | The rate-limit policy for anonymous credential endpoints (register, confirm and resend the email, login, social login `POST /api/v1/auth/external/{provider}/login`, refresh, forgot and reset password, and the second step of a sign-in, `POST /api/v1/auth/mfa/verify`) for the two signed-in routes that check a password or a code (changing a password and `POST /api/v1/auth/step-up`) and for `POST /api/v1/auth/me/phone`, which sends a paid text, twelve routes in all (`AuthStrictRoutesTests` pins the list): a fixed window partitioned by `ip:{address}` only (the address the forwarded-headers middleware leaves, so a spoofed `X-Forwarded-For` cannot pick a partition), `RateLimiting:AuthStrictPermitLimit` requests (default 10) per `RateLimiting:AuthStrictWindow` (default 1 minute). An endpoint opts in with `.RequireRateLimiting(RateLimitPolicies.AuthStrict)`; the global limiter still applies. A rejection is the same 429 `rate_limit.exceeded` problem with `Retry-After`. |
<!--#if (files)-->
| `RateLimitPolicies.FilesUpload` (`"files-upload"`) | The rate-limit policy of the Files module's upload, `POST /api/v1/files`: a fixed window partitioned like the global limiter (`user:{sub}`, else `ip:{address}`), 30 requests a minute (`HttpSecurityExtensions.FilesUploadPermitLimit`, no setting). The global limiter still applies; a rejection is the same 429 `rate_limit.exceeded` problem with `Retry-After`. |
<!--#endif-->
| `services.AddApiLocalization(configuration)` | Binds and validates `Localization`, configures request localization, and sets FluentValidation's process-wide language manager to `ValidationMessageTranslations` (adds `ms` and `zh-Hans`). |
| `app.UseApiLocalization()` | Sets the default thread cultures to `DefaultCulture` (for background work) and adds the request localization middleware. Register it after `UseAuthentication` (so the `locale` claim is visible) and before `UseExceptionHandler`. |
| `ApiLocalizationExtensions.CreateRequestLocalizationOptions(options)` | The `RequestLocalizationOptions` the API uses: the providers `UserLocaleClaimCultureProvider` then `Accept-Language` (no query string, no cookie), UI cultures from the settings, formatting culture fixed to the default, parent-culture fallback, `Content-Language` echoed. |
| `UserLocaleClaimCultureProvider` | Reads the `locale` claim (`LocaleClaimType`) of the authenticated request principal and offers it as the UI culture only; the formatting culture stays the default. It runs before `Accept-Language`, so a signed-in user's saved language wins over the browser's (decision D7). A missing claim, an anonymous principal, or a value that is unsupported even after parent fallback (`fr-FR`, a malformed name) leaves the choice to `Accept-Language`, and from there to the default culture. |
| `ApiLocalizationOptions` | `DefaultCulture`, `SupportedUICultures` (section `Localization`). |
| `builder.AddObservability()` | Serilog (levels from `Serilog`, `Application`/`Environment` properties, sensitive-data masking, `access_token` and `input_token` masking through `AccessTokenRedactionEnricher`, and every `ILogEventSink`, enricher or filter registered as a service, `ReadFrom.Services`), the request-activity listener, and, when `OTEL_EXPORTER_OTLP_ENDPOINT` is set, OTLP export of logs, traces and metrics. |
| `app.UseRequestLogging()` | Serilog request logging: one event per request, with `UserId`, `ApiVersion` (the `n` of a `/api/v{n}` path) and `ClientVersion` (the `X-Client-Version` request header, only when it is 1 to 64 characters of letters, digits, `.`, `_`, `+` or `-`); usage per version is also in the ASP.NET Core metrics, whose `http.route` contains `/api/v1`. Healthy `/health` requests at `Verbose`, exceptions and 5xx at `Error`. `RequestPath` is the path without the query string, so a credential sent as `access_token` (a SignalR hub ticket) never reaches it. |
| `endpoint.WithNoStore()` (`NoStoreEndpointExtensions`) | `Cache-Control: no-store` and `Pragma: no-cache` on every answer of the endpoint, refusals included, through an endpoint filter: for answers that carry a credential or the user's data (Auth's login, refresh and `GET me`, a hub ticket). Moved here from Auth in Plan 3 so other modules can use it. |
| `AccessTokenRedaction`, `AccessTokenRedactionEnricher` | `AccessTokenRedaction.Redact(text)` replaces the value of every `access_token` and `input_token` query parameter (any case, also `access%5Ftoken` and `input%5Ftoken`) with `[Redacted]`: a SignalR hub ticket, and the user's Facebook token and the app's `{AppId}|{AppSecret}` that social login sends to the Graph API. The enricher, added by `AddObservability`, applies it to every **top-level** string property of every log event before any sink (a string nested in a structure, sequence or dictionary property, and an exception's message, are not masked: never log a URL with an `access_token` inside an object or an exception message), which covers rendered messages too, such as ASP.NET Core's own `Request starting` line with its `QueryString` (normally off: `Microsoft.AspNetCore` logs at `Warning`). The ASP.NET Core trace instrumentation applies it to the `url.query` tag and the HttpClient one to the `url.full` tag (below). Blueprint review 2.10. |
| `SensitiveDataDestructuringPolicy` | Masks with `***` the values of properties whose name contains `password`, `token`, `secret`, `otp` or `apikey` (case-insensitive) when an object is logged with `{@Name}`, including nested objects. Dictionary keys and plain strings are not inspected: never log secrets as message arguments. |

<!--#if (caching == "redis")-->
With `Caching:Provider = redis`, `AddPlatformRedis` replaces `IFixedWindowLimiterFactory` with a limiter whose count Redis shares across the instances; its `AttemptAcquire` refuses without counting while Redis can be called ([platform-redis](platform-redis.md#rate-limiting)).

<!--#endif-->
## Error responses

Every problem response, whoever writes it, goes through `ProblemDetailsSetup.Customize`, the one place messages are localized:

- adds `traceId` (the W3C trace id, the same as `X-Trace-Id`);
- adds `code` `http.{status}` when the writer set none (unknown route, wrong method, …);
- replaces `detail` with the message for `code` from the registered `*ErrorMessages` sets in the request's UI culture, filling `{placeholders}` from `params`; without a message the English detail (or the title) stays.

`GlobalExceptionHandler` answers `BadHttpRequestException` with its status (400) and `request.malformed`, and anything else with 500 `server.unexpected_error`; only in Development does it add the exception text in `exceptionDetails`. `detail` is always the generic, localized message.

Error codes (messages in `Resources/CommonErrorMessages.resx`, `.ms.resx`, `.zh-Hans.resx`):

| Code | HTTP | Message (en) |
|---|---|---|
| `validation.failed` | 400 | One or more validation errors occurred. |
| `request.malformed` | 400 | The request is malformed. |
| `server.unexpected_error` | 500 | An unexpected error occurred. |
| `rate_limit.exceeded` | 429 | Too many requests. Try again later. |
| `http.400`, `http.401`, `http.403`, `http.404`, `http.405`, `http.415` | as named | Generic messages for body-less status responses. |
| `pagination.invalid_cursor`, `pagination.cursor_mismatch`, `pagination.invalid_sort` | 400 | Declared in Application.Common's `PaginationErrors` ([application-common](application-common.md#pagination)). |

## Observability

- Console: readable template in Development, compact JSON elsewhere.
- OTLP (when `OTEL_EXPORTER_OTLP_ENDPOINT` is set): Serilog's OpenTelemetry sink for logs; traces from ASP.NET Core (without `/health`), `HttpClient`, SqlClient and EF Core; metrics from ASP.NET Core, `HttpClient` and the runtime, plus every meter a module adds with `ConfigureOpenTelemetryMeterProvider`, such as the Auth module's `TemplateName.Auth` ([auth.md](../modules/auth.md#observability)).
  <!--#if (notifications)-->
  The Notifications module adds `TemplateName.Notifications` ([notifications.md](../modules/notifications.md#observability)).
  <!--#endif-->
  `OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf` switches from gRPC to HTTP. The endpoint is read once at registration, so tests cannot switch export on or off with configuration overrides.
- `RequestActivityBackgroundService` keeps an `ActivityListener` on the `Microsoft.AspNetCore` source, so every request has a real W3C trace id even when OpenTelemetry is off.
- `OpenTelemetry.Instrumentation.EntityFrameworkCore` is the prerelease `1.19.1-beta.1`, the only prerelease dependency (no stable version exists; [ADR 0013](../adr/0013-prerelease-ef-core-opentelemetry-instrumentation.md)).
- With export on, ASP.NET Core server spans carry the query string in `url.query`. The instrumentation (1.19) masks every query value by default (`?id=Redacted&access_token=Redacted`); `ConfigureAspNetCoreTracing` additionally masks any `access_token` value in that tag (`access_token=[Redacted]`), so a hub ticket stays out of the trace store even when the default is switched off (`OTEL_DOTNET_EXPERIMENTAL_ASPNETCORE_DISABLE_URL_QUERY_REDACTION`). Other query values are then recorded as sent: never put another secret in a query string.
  <!--#if (notifications)-->
  `Notifications/HubTests.Ticket_value_is_not_logged_or_traced` pins both the logs and the traces.
  <!--#endif-->
- With export on, HttpClient spans carry the outgoing URL in `url.full`. The HttpClient instrumentation (1.20.1, verified in its package README and binary) also masks every query value by default (`?input_token=Redacted&access_token=Redacted`; switched off by `OTEL_DOTNET_EXPERIMENTAL_HTTPCLIENT_DISABLE_URL_QUERY_REDACTION=true`), and `ConfigureHttpClientTracing` additionally masks any `access_token` and `input_token` value in that tag, so the Graph API calls of social login keep the user's token and the app secret out of the trace store either way. The URI `IHttpClientFactory` logs (`Start processing HTTP request`) has its query redacted by .NET itself unless `System.Net.Http.DisableUriRedaction` is set, and the Serilog enricher masks the two parameters behind that (`AccessTokenRedactionTests`).

## Preconditions (`If-Match`) and `ETag`

`Concurrency/` serves the update endpoints of ADR 0038:

- `IfMatchHeader.TryParse(string? header, out IfMatch ifMatch)` reads the header an endpoint binds with `[FromHeader(Name = "If-Match")] string? ifMatch`: absent is `IfMatch.None`, `*` is `IfMatch.Any`, a list of quoted tags is `IfMatch.Of(...)` (a weak `W/"..."` tag is accepted but never matches; a comma inside a tag's quotes belongs to the tag; empty list elements are ignored, RFC 9110 5.6.1.2). False for anything else, including a list with no tag; answer it with `IfMatchHeader.Malformed()` (400 `request.malformed`).
- `result.WithEntityTag(tag)` sets `ETag` on a success result (`TypedResults.Ok(...)`, `TypedResults.NoContent()`).
- `.ProducesEntityTag()` marks an endpoint whose 2xx responses carry `ETag`; `AddEntityTagHeaders()` (registered next to `AddBearerSecurity()`) documents the header in the OpenAPI document. An update also declares `.ProducesProblem(StatusCodes.Status412PreconditionFailed)`.
- `ErrorType.PreconditionFailed` maps to 412 in `ToProblem`.

## Configuration

`Cors`, `RateLimiting`, `ForwardedHeaders`, `Localization`, `Serilog` and `OTEL_EXPORTER_OTLP_*`, with defaults, validation and known limitations, are listed in [`docs/services/api.md`](../services/api.md#configuration).

## How to use from a module

```csharp
// Endpoints/LeaveRequestEndpoints.cs
group.MapGet("/{id:guid}", GetByIdAsync)
    .Produces<LeaveRequestResponse>()
    .ProducesProblem(StatusCodes.Status404NotFound);

private static async Task<IResult> GetByIdAsync(
    Guid id,
    IQueryHandler<GetLeaveRequestByIdQuery, LeaveRequestResponse> handler,
    CancellationToken cancellationToken)
{
    var result = await handler.HandleAsync(new GetLeaveRequestByIdQuery(id), cancellationToken);

    return result.IsSuccess ? TypedResults.Ok(result.Value) : result.ToProblem();
}
```

A protected endpoint names its permission; an anonymous one says so explicitly:

```csharp
group.MapPost("/{id:guid}/approve", ApproveAsync).RequirePermission(SamplePermissions.LeaveRequestApprove);
group.MapPost("/login", LoginAsync).AllowAnonymous();
```

An endpoint that acts as the caller takes the caller from `ICurrentUser`, never from the request body.
<!--#if (includeSample)-->
The Sample module's approve endpoint is the example (`docs/modules/sample.md`).
<!--#endif-->
The permission policy only lets a signed-in user with an id through, but the endpoint still fails closed with a body-less 401 (which becomes the `http.401` problem) if `UserId` is null.

Modules never write ProblemDetails, headers or translations themselves: they return an `Error` with a code (and parameters), and add the code's messages to their own `*ErrorMessages.resx` files.

## Tests

Unit: `tests/TemplateName.UnitTests/Web/` (result mapping, exception handler, error pipeline, middleware, current user including `SessionId`, `AuthTime` and `AuthMethods`, permission handler and `RequirePermission`, the fallback policy, the `auth-strict` policy through the real rate limiter (`RateLimitingPolicyTests`), the limiter factory (`FixedWindowLimiterFactoryTests`: the in-memory default allows the limit then refuses with `Retry-After`, does not queue and replenishes itself; the three policies ask the registered factory with their names, partition keys and limits; `AddHttpSecurity` keeps a factory registered before it), the locale claim provider through the real localization middleware (`UserLocaleClaimCultureProviderTests`), observability, masking, `AccessTokenRedactionTests` for the `access_token` masking of log events and of the `url.query` tag) and `Localization/`. Integration: `Host/HostTests`, `Host/HttpSecurityTests`, `Host/TraceIdTests`, `Localization/LocalizationTests`, and `Auth/PipelineTests` (anonymous endpoints, the fallback policy, forged tokens, the saved locale) against the test-only `GET /test/protected` endpoint the factory adds, and `Auth/RateLimitOrderTests` (401 and 403 responses are rate limited) which also uses the factory's `GET /test/permission` endpoint, protected by `RequirePermission` for a permission nobody holds. `OpenApiSecurityTests` (unit) generate a real OpenAPI document and check the `Bearer` scheme, the requirement on endpoints with `RequireAuthorization` or `RequirePermission`, and its absence on anonymous endpoints (including `RequireAuthorization().AllowAnonymous()`) and on endpoints without authorization data.
<!--#if (notifications && includeSample && files)-->
`Documentation/OpenApiSnapshotTests` pin the host's document.
<!--#endif-->
<!--#if (includeSample)-->
`Sample/SampleAuthorizationTests` (integration) exercise `RequirePermission` on real module routes.
<!--#endif-->
