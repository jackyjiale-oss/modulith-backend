# 0044. File uploads: an optional Files module with a private local store, and SkiaSharp for images

- Status: Accepted
- Date: 2026-12-04
- Deciders: Lee Jia Le

## Context
`docs/blueprint-review.md` listed file storage as a deferred feature. The owner decided on 2026-12-04 to build it after the scope cutoff, as an optional module behind a generation switch like Notifications; the design is `docs/superpowers/specs/2026-12-04-media-uploads-design.md`. Four facts the design left open had to be settled first: which image library, whether it runs in the chiseled non-root API image, whether a new template parameter is compatible with ADR 0043, and how IIS request limits are handled. Building the module settled several more, recorded below. The module's behaviour in full is [`docs/modules/files.md`](../modules/files.md).

## Options considered
**Image library.** (1) ImageSharp (Six Labors); (2) Magick.NET (ImageMagick); (3) SkiaSharp.

**Storage shape.** (1) An internal `IFileStorage` with a Local provider inside the module; (2) a `Platform.FileStorage` building-block project; (3) presigned direct-to-storage uploads. **Upload shape.** (1) One streamed multipart request through the API; (2) chunked or resumable. **Access.** (1) Private, streamed by the API; (2) signed links.

Rejected, with the reason from the design: a separate storage project (justified only when it removes a NuGet dependency, as `Platform.Redis` does), direct-to-storage and chunked uploads (a later spec behind the same interface), signed links and public files (a bigger permission surface; the cost is that a browser `<video src>` cannot send a bearer token).

## Decision

### Image library: SkiaSharp 4.159.0, MIT
Terms read on 2026-12-04:

- **SkiaSharp, MIT** (`SkiaSharp` and `SkiaSharp.NativeAssets.Linux.NoDependencies` 4.159.0 declare the expression `MIT`; the repository's `LICENSE.md` is the MIT text). No usage fee. Pinned in `Directory.Packages.props` (Label `Files`). `SkiaSharp` brings only the Windows and macOS natives for `net10.0`; the module references the Linux `NoDependencies` build, which links no system library (the chiseled image has no package manager) and has no fontconfig, which the module does not need.
- **ImageSharp is dropped:** its Six Labors Split License gives the Apache-2.0 grant to a direct dependency only for non-profits and companies under 1M USD annual gross revenue (or for open-source or transitive use); everyone else needs the paid commercial licence (`https://sixlabors.com/pricing`). A template for commercial projects cannot pass that on.
- **Magick.NET, Apache-2.0, not chosen:** it bundles all of ImageMagick, a much larger decoder surface to feed untrusted uploads (a judgement, not measured). It is the fallback.

`nuget-license` passes with the four SkiaSharp packages (all `MIT`); no entry in `build/licenses/` was needed. It checks package metadata only: the libraries compiled into `libSkiaSharp` (Skia, libjpeg-turbo, libpng, libwebp) were not checked one by one.

### Native assets in the chiseled image: verified twice
Before the module, a scratch program on `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra` as UID 1654 read a JPEG's size and EXIF orientation from its header without decoding it, re-encoded it without its EXIF and trailing bytes, and wrote a WebP thumbnail. It also showed that **orientation is lost on re-encode** unless the pixels are rotated first, which the processor therefore does. After the module, on 2026-12-04, the template's own API image (`docker build -f build/docker/Dockerfile`) accepted an authenticated JPEG upload in Production, made it `Available` and served its thumbnail as `image/webp` (a RIFF `WEBP` body).

### ADR 0043 and a new template parameter: compatible
ADR 0043 lists "adding a parameter, a value or an endpoint; changing a parameter's default (named in the release notes)" as not breaking. So `files`, default `true`, is a `feat` and a minor. Consequences: a regeneration with the same arguments now includes Files (the release notes say so and name `--files false`); the `modulith-module` item template must still add a module to a project from any earlier 1.x release, which has no Files (the `module-compat` job covers it); the OpenAPI gate reports the new endpoints and the two new `ErrorType` values (`PayloadTooLarge`, `UnsupportedMediaType`) as additions.

### IIS request limits: a shipped `web.config`
IIS request filtering's `maxAllowedContentLength` defaults to 30,000,000 bytes and refuses a larger request with 404.13 before the application sees it; nothing the application sets lifts it (Microsoft's upload documentation, read 2026-12-04, **not run against a real IIS server**). The default video cap is 500 MiB, so the limit is **shipped**, not only documented: `src/Host/TemplateName.Api/web.config` (generated only with `files` on) sets `maxAllowedContentLength` to 525,336,576 bytes (500 MiB plus 1 MiB of multipart framing) inside `<location path="api/v1/files">`, so every other route keeps IIS's default. A project that raises a `Files:Kinds:*:MaxBytes` raises it too.

What publish does with a project `web.config` (SDK 10.0.401, observed): it keeps the project's elements and adds the `aspNetCore` handler to **the first `system.webServer` it finds**. With only the files `<location>` block, the handler landed inside it and the rest of the site would have had none; the shipped file therefore starts with an empty site-wide `<location path="." inheritInChildApplications="false"><system.webServer />`, which receives the handler, and the published file holds both. `docs/deployment/iis.md`'s old sentence that publish overwrites `web.config` was true only for a project without one.

The upload endpoint raises its own ASP.NET Core limit per request (`IHttpMaxRequestBodySizeFeature`), which in-process IIS honours as Kestrel does. **A gap that predates the module:** the host sets `Kestrel:Limits:MaxRequestBodySize` (10 MiB) and never configures `IISServerOptions`, so under in-process IIS the Kestrel limit does not apply and the other endpoints accept up to `IISServerOptions.MaxRequestBodySize`'s default of 30,000,000 bytes. Documented in `iis.md`, not changed. A reverse proxy's body limit (for example nginx's `client_max_body_size`) is documented only; the repository ships no proxy.

### Decisions taken while building it
- **Shape.** `TemplateName.Modules.Files` and `.Files.Contracts`, schema `files`, switch `files`, default on; an internal `IFileStorage` with a Local provider; private files streamed by the API with single-range support; other modules attach by `FileId` through `IFileDirectory` and handle `FileDeletedIntegrationEvent`; no tenancy, no reference counting.
- **Layers.** `FilesOptions` and the type policy (`FileTypeSniffer`, `FileTypePolicy`) are pure Application code. The policy has a fixed table of the extensions it can check by content; an extension must be in it **and** listed in `Files:Kinds`, so an operator cannot allow a type the module cannot check (`svg` and its kin are also refused at start).
- **One file per request: extra parts ignored.** The endpoint streams the first part that has a file name into the store and never reads further, so a second file part is ignored, not refused. Refusing it would mean reading past a stored file and deleting it again, or buffering; ignoring it keeps "no orphan without buffering". No file part, a missing file name, a non-multipart body and an oversized text field stay 400.
- **Quota.** Refused before writing when the owner is already at or over `Files:MaxBytesPerUser`, and after counting when the total plus the size exceeds it; no lock, so concurrent uploads can overshoot by one file.
- **Images.** Decoded into sRGB with the EXIF orientation applied, re-encoded in their own format; GIF stored as uploaded (Skia cannot encode GIF); animated WebP and APNG flattened to the first frame; every thumbnail WebP. A decode at the default 50,000,000 pixels costs about 200 MB (400 MB when rotating); the default stays, and the module page advises lowering it on small hosts.
- **Blob life cycle.** A write goes to the root's `.partial` folder and is moved into place, so a reader never sees half a blob. An upload writes under `tmp/`, moves to `{yyyy}/{MM}/{guid}`, then saves the row; a crash in between leaves a final blob with no row. `FilesCleanupJob` purges deleted and quarantined rows after their retention (blobs first), `tmp/` blobs and `.partial` files older than a day, and **orphans**: final-key blobs more than a day old in the current and the previous two months that no row names as its `StorageKey` or `ThumbnailStorageKey`. Because the sweep deletes whatever the connected database does not name, a storage root belongs to exactly one database, and three brakes hold the sweep back. It is skipped while `files.FileObjects` has no rows. It stops for the run once more than half of at least 200 examined keys are unowned, checked before that lookup's orphans are deleted; a window of fewer than 200 keys is deleted, so a small store is not protected. It deletes at most `Retention:BatchSize` x `Jobs:MaxBatchesPerRun` blobs a run. A thumbnail is owned only through `ThumbnailStorageKey`.
- **Storage root.** `Files:Local:RootPath` must be absolute and outside the site and the content root (the IIS script mirrors the publish folder with `/MIR`); outside Development and Testing the host refuses to start without a usable one. Development and Testing default to a temp folder, which the host creates on start only when the setting is unset. The readiness check `files-storage` probes the root and never creates it. The Docker image owns an empty `/data/files` by its non-root user, so a named volume mounted there is writable.

## Consequences
- A third-party dependency with a native library in the API image (about 12 MB on `linux-x64`); a project that publishes for another OS gets its natives from `SkiaSharp` (Windows, macOS) or needs the matching package. A pin moves only with a check of the image run and of the licence.
- The processing code owns orientation and every decode limit; the library does neither.
- A shipped `web.config` and a storage folder in the image are new template content, generated only with `files` on; the deployment pages carry the storage root, the volume, its backup and the proxy limit.
- Inline PDFs render from the API's origin without a `Content-Security-Policy: sandbox` (a sandbox breaks the browsers' PDF viewers): an open decision for the owner.

## Follow-ups
- Confirm the shipped `web.config`, the 404.13 behaviour and the in-process body limit on a real IIS server (`docs/deployment/iis.md`, manual checklist).
- Decide whether to set `IISServerOptions.MaxRequestBodySize` so the 10 MiB limit holds under IIS in-process.
- Signed links (browser video playback), and whether to sandbox inline files or serve them from another origin.
