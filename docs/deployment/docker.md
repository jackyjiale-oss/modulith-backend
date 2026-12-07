# Docker

The API image, how to build and run it, and how to roll it back. The pipeline that publishes it is in [`README.md`](README.md); the decisions are in [ADR 0033](../adr/0033-delivery-pipeline.md).

None of the commands on this page had been run against a real Docker daemon when it was written (the daemon on the developer machine was unavailable); the `container` job of `ci.yml` is their first execution.

## The image

`build/docker/Dockerfile`, built from the repository root:

- **Build stage** `mcr.microsoft.com/dotnet/sdk:10.0`: copies the project files and `packages.lock.json` of the projects the API references, runs `dotnet restore --locked-mode`, then copies `src/` and runs `dotnet publish`. The restore layer is cached until a project file, a lock file, a `Directory.*` file in the repository root, `global.json` or `Version.props` changes (`src/Directory.Build.props` arrives later, with `src/`, so it must stay free of properties that change what restore resolves). The test projects and the solution file are left out on purpose. **Add a `COPY` line when a project is added to the API's references**; the restore fails loudly if one is missing.
- **Runtime stage** `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra`: no shell, no package manager, a non-root user (`USER $APP_UID`). The `-extra` variant carries ICU and tzdata, which the `ms` and `zh-Hans` resources and the locale and time-zone validation need.
- **Entry point** `dotnet TemplateName.Api.dll`; the same binary has two one-shot modes, `migrate` ([`migrations.md`](migrations.md)) and `healthcheck`.

Nothing is baked in: no secret and no environment-specific setting. Configuration is environment variables (`Section__Key`, arrays `Section__Key__0`), as in [`services/api.md`](../services/api.md#configuration).

```bash
docker build -f build/docker/Dockerfile -t api:local .
```

The build uses a moving base tag, and NuGet Audit runs in the restore, so a newly disclosed advisory can fail the build with no code change of yours; bump the package.

## Running it

Migrate first (the API does not migrate on start outside Development), then start it:

```bash
# ConnectionStrings__Database for migrate is the DDL login (migrations.md); the API gets the runtime login.
docker run --rm -e ConnectionStrings__Database api:local migrate

docker run -d --name api -p 8080:8080 \
  -v /secure/keyring.pfx:/certs/keyring.pfx:ro \
  -e Auth__DataProtection__Certificate__Source=File \
  -e Auth__DataProtection__Certificate__Path=/certs/keyring.pfx \
  -e Auth__DataProtection__Certificate__Password \
  -e ConnectionStrings__Database \
  -e Auth__Jwt__SigningKeys__0__KeyId \
  -e Auth__Jwt__SigningKeys__0__PrivateKeyPem \
  api:local
```

`-e NAME` with no value takes the value from your shell, so the secret is on no command line and in no file. The settings above are the minimum for Production (the key ring certificate is [below](#the-key-ring-certificate); without it the container exits at start); the full list of keys and their defaults is [`services/api.md`](../services/api.md#configuration), and the front-end URLs in `Auth:Links`,
<!--#if (notifications)-->
the SMTP settings in `Notifications:Email`,
<!--#endif-->
`AllowedHosts`, `Cors` and `ForwardedHeaders` are what a real deployment sets as well. The signing key is an EC P-256 private key in PEM ([Auth: access tokens](../modules/auth.md#access-tokens)).

**Port.** The image listens on HTTP 8080 only: `ASPNETCORE_HTTP_PORTS=8080`, `EXPOSE 8080`. TLS ends at the proxy or load balancer. To change the port set **`ASPNETCORE_HTTP_PORTS`**, not `ASPNETCORE_URLS`: the health check reads only the first port number of `ASPNETCORE_HTTP_PORTS` (8080 when it is unset or holds no port number), so a port set only through `ASPNETCORE_URLS` leaves the container reported unhealthy.

**The container still serves plain HTTP on 8080 and does not need an https port.** Outside Development the host enables HTTPS redirection, and once an https port is known (`HTTPS_PORT`, `ASPNETCORE_HTTPS_PORT(S)` or an https URL) it redirects plain-HTTP requests to it. `/health/*` is exempt and never redirects, so the image's health check (which does not follow redirects) keeps getting its answer; every other path would be redirected. Let the proxy do TLS and forward the scheme (below); the application then sees `https` and sends HSTS.

**`AllowedHosts`.** Set it to the public host names **and `127.0.0.1`**, for example `AllowedHosts=api.example.com;127.0.0.1;localhost`. Host filtering answers 400 to any other `Host` header, and the image's health check sends `Host: 127.0.0.1:<port>`: with the public names alone a healthy container reports `unhealthy (400)` and an orchestrator restarts it. Add any host name your load balancer's probe sends as well. `container-verify.sh` starts the image with this shape (`api.example.test;127.0.0.1;localhost`), so CI proves the probes pass with it.

**State.** Nothing is written to the container's file system that matters: the Data Protection key ring is in the database (`auth.DataProtectionKeys`, ADR 0017, wrapped with the certificate below), logs go to the console as compact JSON, and the outbox, inbox and jobs are tables.
<!--#if (files)-->
The one exception is uploaded files, which belong on a volume ([File storage](#file-storage)).
<!--#endif-->
<!--#if (files)-->

## File storage

The Files module keeps uploaded files on disk under `Files:Local:RootPath`, and outside Development and Testing the container **exits at start** when that root is missing, relative or not writable. The image has an empty `/data/files` owned by its non-root user (`APP_UID`, 1654); mount a **named volume** there and point the root at it:

```bash
docker volume create api-files
docker run -d --name api -p 8080:8080 \
  -v api-files:/data/files \
  -e Files__Local__RootPath=/data/files \
  ... api:local
```

A new named volume starts as a copy of the image's folder, owner included, so the non-root user can write to it. A **bind mount** (`-v /srv/api-files:/data/files`) keeps the host folder's owner instead: make it writable by UID 1654 (`chown 1654:1654 /srv/api-files`), or the container exits naming `Files:Local:RootPath`. In Compose, declare the volume under `volumes:` and mount it on the API service the same way.

- **Readiness.** `/health/ready` includes the check `files-storage`, which fails (503) while the root is missing or not writable, for example when a volume is unmounted at run time. `container-verify.sh` starts the image with an anonymous volume at `/data/files` and expects `Healthy`.
- **One volume, one database.** A storage root belongs to exactly one database: never mount one volume into containers of two environments or two databases (the orphan sweep deletes every blob the connected database does not name, after one day). Its brakes skip the sweep while `files.FileObjects` is empty, stop it for the run once more than half of at least 200 examined blobs are unowned, and cap it at `Retention:BatchSize` x `Jobs:MaxBatchesPerRun` deletions a run, but neither a database that names at least half of the blobs nor a window of fewer than 200 blobs (a small store, such as two Development databases sharing the default temp root) is caught ([Files: Retention](../modules/files.md#retention)).
- **Backups.** The files are **not** in the database backup. Back the volume up on the database's schedule and restore the two together: restoring a database backup means restoring the files volume to the same point in time. A row whose file is missing answers 404, and a file with no row is swept as an orphan only within three months.
- **Retention.** Deleted and quarantined files are purged after `Files:Retention:Deleted` and `Files:Retention:Quarantined` (30 days each) by the daily job `FilesCleanup`; until then they still use space on the volume.
- **Several containers** must mount the same storage (a shared volume or a network file system) and use the same database, or a file uploaded through one is not found by another.
- **Disk space.** No total disk cap exists: each account may use up to `Files:MaxBytesPerUser`, so watch the volume's free space.
- **The proxy's body limit.** Uploads reach 500 MiB by default (the video cap), and a proxy in front usually refuses far less: nginx's `client_max_body_size` defaults to 1 MB. Raise it for `/api/v1/files` to the largest `Files:Kinds:*:MaxBytes` plus 1 MiB, and raise the proxy's read timeout for slow uploads ([below](#behind-a-proxy-or-load-balancer)).

### Video thumbnails (ffmpeg)

A video gets a thumbnail only when the project installs ffmpeg and sets `Files__Video__FfmpegPath`; the template's image contains none, and with the setting empty (the default) nothing changes ([Files module: Video thumbnails](../modules/files.md#video-thumbnails), [ADR 0045](../adr/0045-video-poster-with-ffmpeg.md)). The final image is chiseled: no shell, no package manager, and a non-root user (`APP_UID`, 1654). So ffmpeg cannot be installed in it with a package manager; **copy a static ffmpeg binary in from a build stage of your own Dockerfile** (a static build, because a dynamically linked one needs shared libraries the image cannot install), make it readable and executable for the image user, and point the setting at its absolute path. The pattern, with a placeholder for the source (the template names no download and checksum; take the binary from a source you trust, verify its checksum or signature yourself and pin it by digest or hash):

```dockerfile
# In your Dockerfile, not the template's. <source> is a stage or image that holds one static ffmpeg binary you verified.
FROM <source> AS ffmpeg

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra AS final
# ... as in build/docker/Dockerfile ...
COPY --from=ffmpeg --chmod=0555 <path of the binary in that stage> /opt/ffmpeg/ffmpeg
ENV Files__Video__FfmpegPath=/opt/ffmpeg/ffmpeg
USER $APP_UID
```

- **BuildKit.** `COPY --chmod` needs BuildKit, which is the default builder of current Docker; with the legacy builder, set the mode in the source stage instead.
- **Run it as the image user.** The process runs with the API's own permissions, so leave `USER $APP_UID` in place and never run the container as root to make ffmpeg work. Add no capability and no host mount for it.
- **The start-up check.** With the path set the container **exits at start** unless the file exists and `ffmpeg -version` answers within 10 seconds, naming `Files:Video:FfmpegPath`: a wrong path or a binary the image cannot run shows at the deploy, not at the first upload.
- **Temp space.** Each run (and the start-up check) makes a `TemplateName.Ffmpeg-*` folder in the container's temp folder, so with a read-only root file system give it a writable temp folder (a `tmpfs` mount).
- **Keep it updated.** ffmpeg is a native parser of untrusted video and the template does not update it: rebuild the image when ffmpeg publishes a security fix.
- **Licence.** The template does not ship ffmpeg. The ffmpeg binaries the template's tests measured were GPL builds (`--enable-gpl --enable-version3`); a build may be LGPL or GPL, and a project that puts a binary in its image distributes it. Read the terms of **your** build before you ship it ([production checklist](production-checklist.md#file-storage)).
<!--#endif-->

## The key ring certificate

Outside Development and Testing the API does not start unless the Data Protection key ring is wrapped with an RSA certificate that is valid now ([ADR 0042](../adr/0042-key-ring-protected-by-a-certificate.md), [production checklist](production-checklist.md#data-protection-keys-persisted-and-protected)). In a container the certificate is a **PFX file mounted read-only** and its password is a **secret**; the image holds neither:

```bash
docker run -d --name api -p 8080:8080 \
  -v /secure/keyring.pfx:/certs/keyring.pfx:ro \
  -e Auth__DataProtection__Certificate__Source=File \
  -e Auth__DataProtection__Certificate__Path=/certs/keyring.pfx \
  -e Auth__DataProtection__Certificate__Password \
  ... api:local
```

- **The file** is a PFX with the private key, RSA, valid now; the PFX holds both halves, so there is no separate key file. Mount it as a secret or a read-only volume (a Compose or Swarm `secrets:` entry appears under `/run/secrets/`, a Kubernetes `Secret` volume under the path you choose) and keep it out of the build context and out of the repository. The container runs as a non-root user that is not the file's owner, so the file must be readable by that user (`container-verify.sh` uses mode `0644` on a throwaway file).
- **The password** reaches the process as `Auth__DataProtection__Certificate__Password`, taken from your secret store or the orchestrator's secret (`-e NAME` with no value, as above). It is never baked into the image, written in a Compose file in the repository or typed on a command line.
- **Every certificate that ever wrapped a key** stays configured: add each previous one as `Auth__DataProtection__PreviousCertificates__0__Source`, `...__0__Path`, `...__0__Password`, then `__1__...`, each with its own mount. Rotation, the backup set and the recovery steps are in [`restore-backup.md`](../runbooks/restore-backup.md).
- **`migrate` needs none of this.** It builds the host and never starts it, so the `migrate` command above, and the pipeline's migrate step, are given no certificate setting.
- **A container that exits at start** with "The Data Protection key ring is not usable" has printed every problem it found (a missing file, a wrong password, a certificate that is not valid now, a plaintext key, a key wrapped under a certificate that is not listed); read the container log and the runbook.

## The health check

The image declares `HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3`, running `dotnet TemplateName.Api.dll healthcheck`. That mode builds no host and makes one GET to `http://127.0.0.1:<port>/health/live` with a 3 second timeout; it prints one line (`healthy (200)`, `unhealthy (503)`, `unhealthy (307)` for a redirect, which it does not follow, `unhealthy (400)` when `AllowedHosts` leaves out `127.0.0.1`, `unhealthy (TaskCanceledException)`) and exits 0 on a 2xx and 1 otherwise. It probes `/health/live`, which checks nothing but that the process answers, so a database outage does not make Docker or an orchestrator restart healthy containers. Use `/health/ready` (the readiness checks, the database among them) for a load balancer and for the smoke test after a deploy ([`services/api.md`](../services/api.md#health)).

An orchestrator that has its own probes (Kubernetes) points them at `/health/live` and `/health/ready` and may ignore the image's `HEALTHCHECK`.

## Behind a proxy or load balancer

The application sits behind a TLS-terminating proxy. Set `ForwardedHeaders:KnownProxies` or `ForwardedHeaders:KnownNetworks` (`ForwardedHeaders__KnownNetworks__0=10.0.0.0/24`) to the proxy's address or network. With both empty only loopback proxies are trusted, so a proxy on another address has its `X-Forwarded-For` and `X-Forwarded-Proto` ignored: every request then looks like it came from the proxy over plain HTTP, and the rate limiter partitions every caller on the proxy's one address. Make the proxy send `X-Forwarded-For` and `X-Forwarded-Proto`; the behaviour and its limits are in [`services/api.md`](../services/api.md#forwardedheaders). Set `AllowedHosts` to the public host names plus `127.0.0.1` ([above](#running-it)).

Point the proxy's health probe at `/health/ready`, and give it a path that does not need a token (both health routes are anonymous and exempt from rate limiting).

The proxy's request body limit applies before the application's: a request larger than it never reaches the API, and the client gets the proxy's error (nginx answers 413 with its own page). The application refuses bodies over 10 MiB (`Kestrel:Limits:MaxRequestBodySize`) itself.
<!--#if (files)-->
The Files upload route accepts up to the largest `Files:Kinds:*:MaxBytes` plus 1 MiB (501 MiB by default), so raise the proxy's limit for `/api/v1/files` to match, for example `location /api/v1/files { client_max_body_size 501m; proxy_request_buffering off; ... }` in nginx ([File storage](#file-storage)).
<!--#endif-->

## Verifying an image by hand

```bash
bash build/scripts/container-verify.sh api:local      # or ghcr.io/<owner>/<repository>/api@sha256:...
```

It needs `docker`, `openssl`, `curl` and `timeout` (GNU coreutils; on macOS Homebrew installs it as `gtimeout`, so put coreutils' `gnubin` on `PATH` or alias it), and takes a few minutes (`VERIFY_TIMEOUT`, default 120 seconds per wait). It generates an SA password, a signing key and a throwaway key ring certificate (a self-signed PFX, mounted read-only, its password a secret) for the run and writes no secret to a file. Eight checks: start a throwaway SQL Server on a private network; run `migrate` twice (the first retried while the server starts, each attempt stopped when it outlasts what is left of the wait); start the image in Production with the minimum configuration; wait for the image's own `HEALTHCHECK` to say `healthy`; call `/health/ready` and expect 200 `Healthy`; assert the configured user is not root; start the image in Production again without the certificate and expect it to exit non-zero naming `Auth:DataProtection:Certificate`; remove every container and the network, printing the logs first on a failure. Everything it creates carries the label `container-verify=<pid>-<random>` (so two runs on one daemon do not remove each other's objects); `docker ps -a --filter label=container-verify` and `docker network ls --filter label=container-verify` should print nothing afterwards (a `SIGKILL` cannot be cleaned up by the script; remove what it leaves with those filters).

On Windows, run it from Git Bash with `MSYS_NO_PATHCONV=1 TMPDIR=C:/some/folder bash build/scripts/container-verify.sh api:local`: without the first, Git Bash rewrites the certificate subject `/CN=...` into a Windows path and `openssl` fails at once; without the second, the temporary folder is a `/tmp` path that Docker Desktop cannot mount. It passed that way on Docker Desktop on 2026-12-04.
<!--#if (files)-->
It also starts the API with an anonymous volume at `/data/files` and `Files__Local__RootPath=/data/files`, so the `Healthy` answer includes the `files-storage` check.
<!--#endif-->

What the script cannot rule out: it starts the image against an empty database, so the outbox, the recurring jobs, the other background services and the seeding run but have nothing to do, and a problem that appears only with data is not seen. The integration tests that start Production switch those services off.

## The maintenance hook

In maintenance mode ([`README.md`](README.md#maintenance-mode), [ADR 0034](../adr/0034-maintenance-mode-for-contract-phase-releases.md)), which a production release that adds a contract migration runs in, `deploy-production` calls a second project-owned hook around the release:

```bash
bash build/deploy/maintenance.sh on production build/deploy/maintenance.html     # before migrate
bash build/deploy/maintenance.sh off production build/deploy/maintenance.html    # after the smoke test passed
```

The order is `on`, `migrate`, `roll-out.sh`, the smoke test, `off`. The contract, which the header of the file repeats:

- `on` makes every request to the site answer the page (the third argument, `build/deploy/maintenance.html`) with status 503 until `off` runs, **except `/health/live` and `/health/ready`, which it must pass through to the API.** The smoke test of `deploy-production` calls `/health/ready` while `on` is still in place, and `off` runs only after that test passed; a hook that answered the page for the health paths too would fail the smoke test, `off` would never run and the page would stay up although the new version is healthy. `on` is idempotent and must exit non-zero when it could not do it.
- `off` removes it, so the site answers normally again. It is idempotent too.
- Neither step has `always()`. If a later step fails, `off` does not run: **the page stays up and the run fails**, because after a contract migration the previous version cannot run on the schema. The operator restores the database from a backup if a contract migration was applied, redeploys the previous image through `roll-out.sh` (by digest, [Rolling back](#rolling-back)), and runs `bash build/deploy/maintenance.sh off production build/deploy/maintenance.html` by hand once the site is healthy (the health paths are not behind the page, so the smoke test URL can be called while it is up).

`build/deploy/maintenance.sh` ships as a stub that exits 1 with a message, like `roll-out.sh`. A project that sets `DEPLOY_ENABLED` and releases a contract migration without having written it gets a red job at the `on` step, **before the database is touched**. Its header holds examples to start from: nginx and Caddy over SSH, and a load balancer's fixed-response rule; each exempts the two health paths. Replace the body with your own commands and keep credentials in the environment's secrets, passed through `env:` on the workflow step (the workflow steps pass none; add `env:` to them).

**A release that was not detected, and a lookup that cannot answer.** Detection compares with the last successful deployment to the `production` environment, so a contract release that never reached production (the hook stub failing at `on` on the first contract release, a failed staging smoke test or a rejected `production` approval) is still seen by the next release: nothing needs doing by hand. When the stub fails at `on`, write the hook, then run the same release again from its tag. If the lookup cannot answer, the `maintenance` job fails with the cause; dispatch the release by hand with `maintenance: on` (Actions, Run workflow on `cd.yml`, `release` ticked, the `version`, `maintenance` set to `on`), which skips the lookup. A project that deployed by hand before the pipeline existed needs that dispatch once, for its first pipeline release.

A normal Docker release does not call the hook, and staging never does. The template cannot know what sits in front of your API, so it ships no proxy; the page is `build/deploy/maintenance.html`, the file IIS serves as `app_offline.htm`, and **a project edits that one file for its brand and contact**. A proxy can add a `Retry-After` header; the page itself refreshes every 30 seconds. The hook has not been run against a real proxy.

## Rolling back

A container rollback is **redeploying the previous image**: the previous release tag (`x.y.z`) or, better, the previous digest, through the same `roll-out.sh` your project wrote. There is no automatic rollback. The database is not rolled back: every migration is expand-only (ADR 0031), so the previous version runs on the new schema. If a release contracted a column (`[ContractMigration]`), that guarantee ends there; see [`migrations.md`](migrations.md#expand-then-contract). Such a release goes out in [maintenance mode](#the-maintenance-hook), and when it fails the page stays up while you restore the database first. Find the previous digest in the package's version list on GHCR or in the previous `cd.yml` run (`image` job output).
