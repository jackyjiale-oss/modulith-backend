# TemplateName

> Describe what TemplateName does.

## Prerequisites

- [.NET SDK](https://dotnet.microsoft.com/download) 10.0.401 or a later 10.0 feature band (pinned in `global.json`)
- [Docker Desktop](https://www.docker.com/products/docker-desktop/) (local SQL Server, the Aspire dashboard and the integration tests)

### Windows: long paths

Windows stops at 260 characters per path unless long paths are enabled. The longest file a build writes (a compiled `.resources` file under `src/BuildingBlocks/*.Infrastructure.Common/obj/`) is about 140 characters plus twice the project name below the project root, so a root longer than roughly 90 characters breaks the build with `Cannot write to the output file ... could not find a part of the path`. `Directory.Build.targets` checks this before compiling and stops with error `TN0001`, which states the projected length. Fix it in one of three ways:

1. Enable long paths, once per machine, in an elevated PowerShell, then reopen the terminal and IDE: `New-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem" -Name LongPathsEnabled -Value 1 -PropertyType DWORD -Force`. The check then passes silently.
2. Clone or generate the project in a shorter folder such as `C:\src\`; `TN0001` says by how many characters.
3. Bypass the check with `-p:SkipPathLengthCheck=true` (the build can still fail).

## Run the backend

```bash
cp .env.example .env                 # then set your own SQL_SA_PASSWORD
docker compose up -d                 # the local services of docker-compose.yml
git init                             # skip if this folder is already a repository
git config core.hooksPath .githooks  # commit-message check (CONTRIBUTING.md)
chmod +x .githooks/commit-msg        # the hook must be executable (harmless on Windows)
dotnet user-secrets set "ConnectionStrings:Database" \
  "Server=127.0.0.1,1433;Database=TemplateName;User Id=sa;Password=<from .env>;TrustServerCertificate=True" \
  --project src/Host/TemplateName.Api
dotnet user-secrets set "Database:ApplyMigrationsOnStartup" "true" --project src/Host/TemplateName.Api
dotnet user-secrets set "Auth:Seed:AdminEmail" "admin@localhost.test" --project src/Host/TemplateName.Api
dotnet user-secrets set "Auth:Seed:AdminPassword" "<value>" --project src/Host/TemplateName.Api
dotnet run --project src/Host/TemplateName.Api
```

SQL Server needs several seconds on its first start: if the API stops at the migration step, wait until the container is ready (`docker compose logs sqlserver` shows `SQL Server is now ready for client connections`) and run it again. The connection string uses `127.0.0.1`, not `localhost`, because `localhost` can hang on some Windows setups.

Local development settings are not committed: `appsettings.Development.json` is git-ignored. The two settings above that are not secrets (`Database:ApplyMigrationsOnStartup` and `Auth:Seed:AdminEmail`) can live in such a local file instead of user secrets, along with `"OTEL_EXPORTER_OTLP_ENDPOINT": "http://localhost:4317"` (the Aspire dashboard) and a Serilog `MinimumLevel:Default` of `Debug`.

With these settings the API applies the module migrations on startup and seeds the roles, the permissions and the first administrator, `admin@localhost.test`, with the password you set above (12 to 128 characters; choose your own and never commit it). Sign in as that administrator with `POST /api/v1/auth/login` in Scalar and send the returned `accessToken` as a bearer token. Remove `Auth:Seed:AdminPassword` from user secrets after the first start.
<!--#if (notifications)-->
Docker Compose starts SQL Server, the Aspire dashboard and Mailpit. Emails (account confirmation, password reset, security notices) are not delivered anywhere locally: Mailpit catches them, rendered in the recipient's language (`en`, `ms` or `zh-Hans`, the `locale` sent on registration), and its inbox is at <http://localhost:8025>. The Notifications module sends them in the background, so an email arrives a few seconds after the request (the Auth outbox and the delivery worker each poll every 5 seconds: two polling intervals, about 10 s, plus processing). Signed in, `GET /api/v1/notifications/inbox` lists the user's in-app notifications (a password change creates one, and an email), `GET /api/v1/notifications/inbox/unread-count` counts the unread ones, and a browser opens the SignalR hub at `/hubs/notifications` with a single-use ticket from `POST /api/v1/notifications/hub-tickets` to receive new ones live (client example: [`docs/modules/notifications.md`](docs/modules/notifications.md#realtime-hub)). The SMTP settings are `Notifications:Email:*` (they were `Auth:Email:*` in earlier versions: the API refuses to start while the old section is set).
<!--#endif-->

A project generated with `--notifications false` has no consumer for Auth's integration events; add your own to deliver verification and reset codes.

| What | URL |
|---|---|
| API reference (Scalar) | <https://localhost:5001/scalar/v1> |
| Health (readiness) | <https://localhost:5001/health/ready> |
| Aspire dashboard (logs, traces, metrics) | <http://localhost:18888> |
<!--#if (notifications)-->
| Mailpit inbox (emails the API sends) | <http://localhost:8025> |
<!--#endif-->

<!--#if (caching == "redis")-->
**Optional: Redis.** By default the permission cache and the rate-limit counters
<!--#if (notifications)-->
(and the SignalR pushes)
<!--#endif-->
live in the memory of one instance, and nothing needs Redis. To share them across instances, start the Valkey service (a Redis-compatible server, behind the compose profile `redis`) and switch the provider on: `docker compose --profile redis up -d`, then `Caching__Provider=redis ConnectionStrings__Redis=localhost:6379 dotnet run --project src/Host/TemplateName.Api`. With Redis down the API keeps serving from the database and `/health/ready` answers 200 `Degraded` ([`docs/building-blocks/platform-redis.md`](docs/building-blocks/platform-redis.md)).

<!--#endif-->
## Modules

| Module | Document |
|---|---|
| Auth (sign-in, social login, tokens, sessions, two-step verification with recovery codes, step-up and trusted devices, roles, permissions, audit log) | [`docs/modules/auth.md`](docs/modules/auth.md) |
<!--#if (notifications)-->
| Notifications (every email and in-app message, the inbox, the SignalR hub, preferences, quiet hours) | [`docs/modules/notifications.md`](docs/modules/notifications.md) |
<!--#endif-->
| Audit (the audit trail of field changes: who changed what, from which value to which, `GET /api/v1/admin/audit/trails`) | [`docs/modules/audit.md`](docs/modules/audit.md) |
<!--#if (includeSample)-->
| Sample (leave requests) | [`docs/modules/sample.md`](docs/modules/sample.md) |
<!--#endif-->
<!--#if (files)-->
| Files (streamed uploads of images, documents and video checked by content, image clean-up and thumbnails, private downloads, `IFileDirectory` for attaching a file from another module) | [`docs/modules/files.md`](docs/modules/files.md) |
<!--#endif-->

A new module gets its own page, copied from [`docs/modules/_template.md`](docs/modules/_template.md); the recipe "Adding a module" below creates it with the module.

## Switches

Four switches choose the parts of the template when a project is generated. Each is on by default, so `dotnet new modulith-backend -n Acme.Hr` generates everything. To leave parts out, pass any of them:

```bash
dotnet new modulith-backend -n Acme.Hr --notifications false --includeSample false --caching memory --files false
```

| Switch | What it removes |
|---|---|
| `--notifications false` | the Notifications module (`src/Modules/Notifications`), its tests, its page, its SignalR hub and the Mailpit service of `docker-compose.yml` |
| `--includeSample false` | the Sample module (`src/Modules/Sample`), its tests, its page, and the tests that run through it |
| `--files false` | the Files module (`src/Modules/Files`), its tests, its page, its ADR, the host's `web.config` (an IIS request limit for the upload route), the storage folder of the Docker image and the SkiaSharp packages |
| `--caching memory` | `Platform.Redis` (the optional Redis project), its tests, its page, the Valkey service of `docker-compose.yml`, the `Caching:Redis` settings and the Redis packages (`StackExchange.Redis`, `Microsoft.Extensions.Caching.StackExchangeRedis`, `Microsoft.AspNetCore.SignalR.StackExchangeRedis`) |

`--caching memory` does not change the runtime default: `Caching:Provider` is `memory` either way. A project generated with `--caching memory` that sets `Caching:Provider` to `redis` refuses to start, and the message names `AddPlatformRedis`.

A project generated with `--notifications false` keeps Auth as it is: Auth still publishes its integration events, and nothing consumes them. Add your own consumer to deliver verification and reset codes.

Tests that need a removed part are removed with it; nothing is rewritten to stand in for them.

- With `--notifications false`, the integration tests that read a token from the recorded email (the confirmation and password-reset flows) are gone.
- With `--includeSample false`, the project has no integration test of the idempotency middleware, of `ErrorMessageLocalizer`, of the localization of validation errors by `Accept-Language`, or of the HTTP audit-trail route with its trace id: all of them ran through Sample.
- With `--caching memory`, the Redis integration tests and the Platform unit tests (limiter, health check, backplane, resilient cache) are gone.
- With a module switched off (`--notifications false`, `--includeSample false` or `--files false`), the OpenAPI snapshot (`OpenApiSnapshotTests` and its `verified.json`) is not generated, because one file lists every route. The breaking-change gate of [`docs/api-compatibility.md`](docs/api-compatibility.md) then has no baseline and only warns.

A project generated with any of `--notifications false`, `--includeSample false`, `--caching memory` or `--files false` has no `packages.lock.json` in the host project and the three test projects, because their contents depend on the switches. Run `dotnet restore` once after generating, then commit the four lock files; until then CI's `dotnet restore --locked-mode` fails on the missing lock files, and the Docker build fails before its restore, at the `COPY` of the API's `packages.lock.json`.

The template's own checks of these projects come close to their CI: for each combination it generates the project, builds it, runs its tests with coverage and holds them to the 80 % line gate, checks the formatting (`dotnet format`) and the dependency licences. It does not build the Docker image of a combination, and `dotnet restore --locked-mode` cannot catch dependency drift in the four lock files that the first restore writes, so watch the first push of such a project for those two.

The decision and its costs are in [ADR 0035](docs/adr/0035-template-switches-by-engine-conditionals.md).

## Testing

```bash
dotnet test                                              # unit, architecture and integration tests (Docker must be running)
dotnet test --project tests/TemplateName.UnitTests         # unit tests only
dotnet test --project tests/TemplateName.ArchitectureTests # architecture rules only
dotnet test --config-file coverage.testconfig.json --coverlet --results-directory TestResults   # with coverage, as CI does
```

CI (`.github/workflows/ci.yml`) also checks formatting (`dotnet format --verify-no-changes`), builds in Release with warnings as errors, and fails below 80 % line coverage on SharedKernel, Application.Common and the module Domain and Application namespaces.

## Recipes

### Adding a module

Install the template package once (`dotnet new install Modulith.Backend.Templates`, or `dotnet new install <path>` from a checkout of the template repository; either registers `modulith-module` next to `modulith-backend`), then run this at the solution root, with your own module name (PascalCase):

```bash
dotnet new modulith-module -n Billing --prefix TemplateName [--contracts true] --allow-scripts yes
```

`--prefix` is this project's own name, as above. Add `--contracts true` when the module offers integration events or public interfaces to other modules; without it the module is one project, as Audit is. **Always pass `--allow-scripts yes`**: without it, `no` writes the files and exits 104, and a shell that cannot answer the engine's prompt waits forever.

The command creates `src/Modules/{Module}/` (the module project: DbContext, outbox, an empty permission source, the error-message class and its three `.resx` files, the layer folders, and the Contracts project when asked) and `docs/modules/{module}.md` (kebab-case, as `DocumentationTests` expects). It then runs `build/scripts/add-module.sh`, which

- registers the module in `Program.cs` and references it from the API and the unit, architecture and integration test projects;
- adds it to the solution, copies its projects and lock files in the Dockerfile and lists it in `Assemblies` of the architecture tests, in `docs/README.md` and as a commit scope (`build/scripts/check-commit-msg.sh`, `CONTRIBUTING.md`);
- runs `dotnet tool restore`, `dotnet restore`, `dotnet ef migrations add Create{Module}Schema` and `dotnet build -c Release`, and lists what to commit (the new `packages.lock.json` files included).

It generates no route and no entity: write the first use case by hand, test first, then fill in the page.

Most shared files are edited at an anchor comment in them; the two exceptions are the commit-scope list in `build/scripts/check-commit-msg.sh` (the value of `ALLOWED_SCOPES`) and the index row in `docs/README.md`. When you have edited a file so that its anchor is gone, that one edit is skipped, the exact lines to add are printed as `add by hand:` and the script exits 1 with the commands to run by hand.

On Windows, run the command from Git Bash: PowerShell and cmd can pick up the `bash.exe` of WSL, which then fails.

When the script fails, `dotnet new` itself exits 105; the script's own lines naming the cause are above that line.
If an edit was skipped, the module is already registered: add the printed `add by hand:` lines yourself, then run the commands printed as `then run:` by hand. Running the script again changes nothing and exits 2.
If a `dotnet` step failed instead, the module is also already registered: fix the cause and run the commands printed as `then run:` by hand.
Only when the script stopped before it registered the module in `Program.cs` (the module is not in `Program.cs` yet), fix the cause and run this from the project root, with your own module name (the flags stand in for the marker file, which a finished run deletes):

```bash
bash build/scripts/add-module.sh --name Billing --prefix TemplateName
```

Running the `dotnet new` command again for a module that exists changes nothing. Removing a module stays manual.

### Adding an error message or a language

Error messages are `.resx` resources keyed by the error code (ADR 0009). Clients get the stable `code` and `params`; only `detail` follows `Accept-Language` (`en`, `ms`, `zh-Hans`; anything else gets English).

**Add an error message**

1. Declare the error in the module's `Domain/{Aggregates}/{Aggregate}Errors.cs`, for example `Error.NotFound("leave.not_found", $"Leave request '{id}' was not found.") with { Parameters = new Dictionary<string, object?> { ["id"] = id } }`. Parameters are returned to clients: no secrets or personal data.
2. Add the code as a key to `Resources/{Module}ErrorMessages.resx` (English), `.ms.resx` and `.zh-Hans.resx`, with the same `{placeholders}` in every language. Mark a translation you could not have reviewed with `<comment>Draft – needs native review</comment>`.
3. Run `dotnet test --project tests/TemplateName.ArchitectureTests`: `TranslationTests` fails on a missing key, an extra key, a placeholder mismatch, or an error code without an English message.

A new module creates `Resources/{Module}ErrorMessages.cs` (an empty `internal sealed class`) next to its three `.resx` files, calls `services.AddErrorMessages<{Module}ErrorMessages>()` in `Add{Module}Module`, and adds the marker to `Assemblies.ErrorMessageResources` in the architecture tests.

**Add a language**

1. Add a `{Marker}.{culture}.resx` next to every `*ErrorMessages.resx` (under `src/BuildingBlocks/` and `src/Modules/`) with every key translated.
2. Add the culture to `Localization:SupportedUICultures` in `appsettings.json`.
3. Add the culture to `TranslationTests` and its FluentValidation messages to `ValidationMessageTranslations` (Web.Common) if FluentValidation does not ship that exact culture.
4. Have a native speaker review the new strings before the next release.

### Adding a paged list endpoint

List endpoints page by cursor (keyset), never by offset (ADR 0010). Clients send `pageSize` (default 20, max 100), `cursor`, `sort` (`-createdAt`, `startDate,-createdAt`) and `includeTotalCount`, and get `{ items, pageSize, nextCursor, previousCursor, totalCount? }`.
<!--#if (includeSample)-->
The Sample module's `GET /api/v1/sample/leave-requests` (`Application/LeaveRequests/List/`) is the worked example.
<!--#endif-->

1. **Allow-list the sort fields.** Add `{Aggregates}SortFields` next to the query: one `SortField(apiName, "[Column]", typeof(T))` per sortable field (camelCase API name, a bracketed column constant, a non-nullable column), the `Id` tie-breaker, `Allowed` and `Default`. Column names are written into SQL, so they are only ever these constants, never request text.
2. **Index every allowed sort.** In the entity configuration add one index per sort, `(filter columns…, SortColumn, Id)`, for example `HasIndex(x => new { x.EmployeeId, x.CreatedAt, x.Id })`, then generate a migration with `dotnet ef migrations add` (see the module page). Migration review checks that each allowed sort has its index. Combinations without one (a multi-term sort such as `startDate,-createdAt`, or a filter that does not lead the sort's index, such as `employeeId` with `sort=startDate`) fall back to a scan plus a top-N sort: allow-list only covered sorts, or add the index.
   <!--#if (includeSample)-->
   The second example is from the Sample module.
   <!--#endif-->
3. **Write the query, validator and handler.** `List{Aggregates}Query(filters…, CursorPageRequest Page) : IQuery<CursorPage<{Item}Response>>`; the validator checks `Page.PageSize` is 1 to `CursorPageRequest.MaxPageSize` (`.OverridePropertyName("PageSize")`, so the error key is `pageSize`). The handler:
   - parses the sort with `SortSpecification.Parse(page.Sort, Allowed, Id, Default)`;
   - hashes the canonical filter text with `CursorCodec.ComputeFilterHash("employeeId=…;status=…")` and, when a cursor was sent, decodes it with `CursorCodec.Decode(cursor, sort, filterHash)` (return the error on failure);
   - builds `KeysetSqlBuilder.Build(sort, cursor, page.PageSize)` and runs `SELECT TOP (@Take) … WHERE IsDeleted = 0 AND {filters} AND {WhereClause} ORDER BY {OrderByClause}` with Dapper, adding `Take` and the filter values to `keyset.Parameters`; with `IncludeTotalCount` it also runs `SELECT COUNT_BIG(*)` with the same filters and no keyset;
   - marks `DateTime` columns `DateTimeKind.Utc` and returns `CursorPageBuilder.Build(rows, keyset, cursor, sort, filterHash, row => [.. sort.Terms.Select(term => ValueOf(row, term.Field))], totalCount)`. Key values come from the fetched rows, so they are exactly what SQL Server stored.
4. **Map the endpoint.** `group.MapGet("/", ListAsync)` with an `[AsParameters]` request record whose parameters carry `[FromQuery(Name = "camelCase")]` (otherwise OpenAPI lists them in PascalCase), `.Produces<CursorPage<{Item}Response>>()` and `.ProducesValidationProblem()`.
5. **Test it** against SQL Server: walking forward and backward visits every row once, rows inserted between pages cause no duplicates, ties on the sort value are broken by `Id`, filters and sort apply, soft-deleted rows never appear, and a changed sort or a tampered cursor gets `400 pagination.cursor_mismatch` or `400 pagination.invalid_cursor`.

## Documentation

The index is [`docs/README.md`](docs/README.md).

- [`docs/architecture/overview.md`](docs/architecture/overview.md): module map, request lifecycle, data ownership, decisions
- [`docs/services/api.md`](docs/services/api.md): pipeline, every configuration section with defaults, health, environments, migrations
- [`docs/building-blocks/`](docs/building-blocks/): SharedKernel, Application.Common, Infrastructure.Common, Web.Common
  <!--#if (caching == "redis")-->
  and Platform.Redis (optional)
  <!--#endif-->
- [`docs/modules/`](docs/modules/): one page per module
- [`docs/adr/`](docs/adr/): architecture decisions
- [`docs/coding-conventions.md`](docs/coding-conventions.md): naming, files and code style
- [`CONTRIBUTING.md`](CONTRIBUTING.md): branches, Conventional Commits, pull requests, releases and licences
- [`CHANGELOG.md`](CHANGELOG.md): release history, generated by release-please

## Releases and licences

release-please (`.github/workflows/release.yml`) keeps a `chore(release): release x.y.z` pull request open from the Conventional Commits on `main`; merging it tags `vx.y.z`, writes `CHANGELOG.md`, bumps `<Version>` in `Version.props` (imported by `Directory.Build.props`) and attaches a generated `THIRD-PARTY-NOTICES.md` to the GitHub Release. Add the repository secret `RELEASE_PLEASE_TOKEN` so CI runs on that pull request ([`CONTRIBUTING.md`](CONTRIBUTING.md), Section 5). The `licenses` CI job checks every NuGet dependency against [`build/licenses/allowed-licenses.json`](build/licenses/allowed-licenses.json); see [`build/licenses/README.md`](build/licenses/README.md).

Generated from [Modulith Backend](https://github.com/jackyjiale-oss/modulith-backend).

## Licence

Add a LICENSE file for this project.
