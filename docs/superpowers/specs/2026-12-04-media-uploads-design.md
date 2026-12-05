# Media uploads: the Files module

Status: implemented (approved 2026-12-04; built on the branch `feat/files-module`, corrected below where the implementation settled a detail differently). Implementation plan: `docs/superpowers/plans/2026-12-04-media-uploads.md`.

## Purpose

Let a generated project accept PDFs, generic documents, images and video, store them safely, and give them back. It ships as an optional module behind a generation switch, in the same way as Notifications. This is a deferred feature of `docs/blueprint-review.md` ("file storage", the post-v1 backlog) and goes beyond the 2026-12-01 scope cutoff by the owner's decision; the cutoff text in `docs/blueprint-review.md` records it.

Success looks like this: a signed-in user uploads a file of an allowed kind through one streamed request; the backend decides what the file really is, ignoring the client's name and content type; images are cleaned and get a thumbnail; the owner (and only the owner, or an administrator) reads it back, with Range support for video; and other modules can attach a file by id without touching the Files tables.

## Decisions taken

| # | Decision | Why |
|---|---|---|
| 1 | A `TemplateName.Modules.Files` module plus `.Files.Contracts`, schema `files`, generation switch `files`, **default on** | Matches Notifications; blueprint 8.5. The default is protected by ADR 0043, so it is chosen now |
| 2 | Storage is an **internal** `IFileStorage` with a Local provider, not a `Platform.FileStorage` project | A separate project is justified only when it removes a NuGet dependency (blueprint-review). Azure Blob and S3 become optional projects when they arrive, as Platform.Redis did |
| 3 | **Streamed multipart** through the API, one file per request, per-kind size limits | Works with Local storage and IIS. Chunked/resumable and presigned direct-to-storage uploads are left to later specs behind the same interface |
| 4 | **Private, streamed by the API**; no signed links, no public files | Smallest permission surface. Consequence: a browser `<video src>` cannot send a bearer token, so web playback needs a fetch with headers; signed links are the follow-up |
| 5 | Post-upload: a scan seam with a pass-through default, EXIF strip by re-encoding, one thumbnail size. No video poster or transcode | Chosen scope. Video processing needs ffmpeg and background jobs: its own spec |
| 6 | Other modules attach by `FileId` through `IFileDirectory` in Contracts; Files raises `FileDeletedIntegrationEvent`; no reference counting | Keeps "no module reads another module's tables" |
| 7 | No tenancy, no visibility column, no related-entity columns | Multi-tenancy is out of scope; access is private; attachment goes through Contracts |

## Data model: `files.FileObjects`

`Id` (ordered sequential GUID, `ValueGeneratedNever()` for the audit rule), `OwnerUserId`, `StorageKey` (random, unique, never derived from a client value), `OriginalFileName` (sanitised, display only), `DeclaredContentType`, `DetectedContentType`, `Kind` (`Image`, `Document`, `Video`), `SizeBytes`, `ChecksumSha256` (both of the final stored bytes), `ThumbnailStorageKey` NULL, `Width` NULL, `Height` NULL, `Status`, the audit columns and the soft-delete columns. `OutboxMessages` and `OutboxMessageConsumers` as in every module that publishes events.

`Status`: `Scanning` then `Available` or `Quarantined`; a delete sets the soft-delete flag (`IsDeleted`, not a fourth status value) and the cleanup job purges the row. There is **no `Uploading` status**: the row is inserted only after the blob is complete, so a failed request leaves no row.

`FileObject` is `[Audited]`; `StorageKey` and every column with a database default carry `[AuditIgnore]`.

## API (literal `/api/v1` routes, ADR 0008)

| Route | Who | Behaviour |
|---|---|---|
| `POST /api/v1/files` | signed in, rate limit `FilesUpload`, quota | multipart, one file part (the first part with a file name); a second file part is ignored and only the first is stored; no file part, a file part without a name, a body that is not multipart and a text field over 8 KiB before the file answer 400 `files.malformed_upload`; 201 with id and `Scanning` status |
| `GET /api/v1/files` | owner | own files, cursor pagination (ADR 0010) |
| `GET /api/v1/files/{id}` | owner | metadata and status; another user's file answers 404 |
| `GET /api/v1/files/{id}/content` | owner | streams with Range (206); 409 `files.not_available` unless `Available` |
| `GET /api/v1/files/{id}/thumbnail` | owner | the image thumbnail, 404 if none |
| `DELETE /api/v1/files/{id}` | owner or `files.files.delete` | soft delete, raises `FileDeletedIntegrationEvent` |
| `GET /api/v1/admin/files` | `files.files.view` | every file, cursor pagination |

Permissions `files.files.view` and `files.files.delete` are held by `SuperAdmin` only by default. Uploading needs no permission; abuse is limited by `Files:MaxBytesPerUser` (the sum over non-deleted files) and the rate limit.

Download headers: `Content-Type` is the detected type; `X-Content-Type-Options: nosniff`; `Content-Disposition: attachment` unless `?inline=true` on an image, pdf or video; the ETag is the checksum (the bytes are immutable); the file name is sanitised and encoded per RFC 6266.

## Upload flow

1. Authorise, rate-limit, and refuse early when `Content-Length` exceeds the largest per-kind limit.
2. Read the stream with `MultipartReader`; never `IFormFile` or `Request.Form`. Write to a temporary key under `tmp/` while computing SHA-256 and counting bytes; the cap counts the bytes received and never trusts `Content-Length`.
3. Sniff the first bytes before writing the rest (`FileTypeSniffer` and `FileTypePolicy`, pure Application logic; the options class `FilesOptions` lives in the Application layer too). The extension, the sniffed type and the allowlist must agree; the policy has a fixed table of the extensions it can check, so an extension must be in that table **and** listed under `Files:Kinds`, otherwise `files.content_mismatch` or `files.type_not_allowed`. The default allowlist: jpg, png, webp, gif; pdf, docx, xlsx, csv, txt; mp4, webm. SVG and HTML are never allowed. Office files are zip containers, so the sniff proves only "zip" there; they are accepted by extension plus the zip signature, and the module page says the check is shallow.
4. Finish the blob under its final key, then insert the row as `Scanning` with its outbox event in one save. If the save fails, delete the blob. A crash between the move and the save leaves a **final** blob with no row; the cleanup job's orphan sweep reclaims it (final-key blobs more than a day old in the current and the previous two months that no row names as its `StorageKey` or `ThumbnailStorageKey`). Saving first and moving second was rejected: the outbox handler could run before the blob exists.
5. The outbox handler (at least once, so it first checks `Status == Scanning`) runs `IFileScanner`, then for an image checks the dimensions from the header against `Files:Images:MaxPixels` before decoding, re-encodes it (dropping EXIF and any trailing payload) and writes the thumbnail, then stores the final size and checksum and sets `Available` or `Quarantined`. Clients poll the metadata endpoint for the status.

The upload endpoint is **not** marked idempotent: `IdempotencyMiddleware` calls `EnableBuffering` and hashes the whole body, which would defeat streaming. A retry creates a new object that the owner can delete.

## Host collisions and deployment

- The global `Kestrel:Limits:MaxRequestBodySize` (10 MiB) stays. Only the upload endpoint raises its own limit to the largest configured per-kind cap.
- `Files:Local:RootPath` must be an absolute path **outside the site and the content root**. The IIS script mirrors the publish folder over the site with `robocopy /MIR` and excludes only `appsettings.Production.json`, `app_offline.htm` and `logs`, so a store inside the site would be erased on every deploy. The Docker image is chiseled and non-root, so it needs a mounted volume its user can write to: `docs/deployment/docker.md` documents the named volume at `/data/files` (`docker-compose.yml` has no API service, so it carries only a `files`-marked comment).
- Outside Development and Testing the host refuses to start when the switch is on and the root is missing, relative, inside the content root or not writable (the rule of ADR 0042). The module's `ready` health check probes it.
- **Settled in the plan:** IIS `requestLimits` (`maxAllowedContentLength`, 30,000,000 bytes by default) are shipped in `src/Host/TemplateName.Api/web.config`, scoped to `api/v1/files` and sized 500 MiB plus 1 MiB; publish merges the handler into it. Reverse-proxy body limits (for example nginx) are documented only (ADR 0044, `docs/deployment/`).
- A new rate-limit policy `FilesUpload` is added in Web.Common beside the existing policies.

## Configuration keys

`Files:Provider` (`local`), `Files:Local:RootPath`, `Files:Kinds:{Image|Document|Video}:Extensions` and `:MaxBytes`, `Files:Images:MaxPixels`, `Files:Images:ThumbnailLongEdge`, `Files:MaxBytesPerUser`, `Files:Retention:Deleted`, `Files:Retention:Quarantined`. Each is documented in `docs/services/api.md` and `docs/modules/files.md`.

## Errors (each in `en`, `ms`, `zh-Hans`)

`files.too_large` (413), `files.type_not_allowed` (415), `files.content_mismatch` (415), `files.malformed_upload` (400), `files.quota_exceeded` (409), `files.not_available` (409), `files.not_scanning` (409, a processing step on a file that is no longer `Scanning`), `files.not_found` (404).

`ErrorType` has no 413 or 415 today, so the work adds `ErrorType.PayloadTooLarge` and `ErrorType.UnsupportedMediaType` to SharedKernel with their mapping in `Web.Common`'s `ToProblem()`. This is the one building-block change; it is additive and names no module.

## Retention

`FilesCleanupJob` (a recurring job, ADR 0026) deletes `Deleted` and `Quarantined` rows after their retention, blobs first, in bounded batches (ADR 0028), and removes temporary blobs and partial writes older than one day and orphan final blobs (see "Upload flow", step 4).

## Dependencies and open risks

- **Image library: SkiaSharp 4.159.0 (MIT)**, with `SkiaSharp.NativeAssets.Linux.NoDependencies` for the image; ImageSharp's split licence was confirmed to carry a fee for larger companies (ADR 0044). The Linux natives were proven in the chiseled non-root API image on 2026-12-04: a JPEG upload became `Available` and its thumbnail was served as `image/webp`.
- No ClamAV container ships; a real scanner is a project's own `IFileScanner`.
- Outbox dispatch latency decides how long a file stays `Scanning`; measure it in the plan and document it.
- Browser `<video>` playback with bearer auth is not solved here (decision 4).

## Tests (written first)

Unit: the sniffer as a table (polyglot, extension mismatch, SVG, truncated, empty), the byte cap, checksum, file-name sanitising, the status transitions, the quota. Integration (SQL Server container plus a temporary directory): each kind uploads; oversize answers 413 and leaves no blob; a mismatch answers 415; the quota is enforced; another user gets 404; a Range request answers 206; quarantine blocks the content; EXIF is gone after processing; the outbox handler is idempotent; delete then the cleanup job purges the blob. Architecture tests apply to the module through their existing rules. The OpenAPI snapshot is updated (multipart declared). Template: the smoke runs with `--files false` as well as the existing switches.

## Template plumbing and docs

The `files` symbol in `template.json`; the `--files` option in `template-smoke.sh`, a `no-files` matrix leg and `--files false` on the all-off legs (the `files` switch is not in the pair legs); `//#if (files)` markers on shared lines; dead-reference patterns; an ADR 0035 amendment; a new ADR 0044 for the storage decisions; `docs/modules/files.md`; the module map, data ownership table and decisions table in `docs/architecture/overview.md`; the deployment pages (IIS root outside the site, Docker volume, proxy limits) and the production checklist; `docs/blueprint-review.md` (the backlog line and the scope cutoff); `bash build/scripts/project-index.sh` regenerated. Ships as `feat(files)`: additive for the API, a new template parameter with a default. ADR 0043 protects existing parameters and their values and lists "adding a parameter" as not breaking, so the `files` parameter (default `true`) is a minor release (`feat`), not a `!`; confirmed against the ADR's full text (ADR 0044). The release notes say that a regeneration with the same arguments now includes Files and name `--files false`.

## Out of scope

Signed links and public files, chunked or direct-to-storage uploads, Azure Blob and S3 providers, video processing, ClamAV, per-file sharing, multi-tenancy, deduplication by checksum, reference counting, and any change to the Sample module.
