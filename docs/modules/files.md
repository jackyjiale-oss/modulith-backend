# Files module

## Purpose and boundaries

The Files module accepts uploads of images, documents and video, decides what each file really is, cleans images and gives them a thumbnail (a video gets one too when the project installs ffmpeg, see [Video thumbnails](#video-thumbnails)), keeps the bytes in a private store and gives them back to their owner. It is optional: a project generated with `--files false` has no Files module, no `files` schema and no `web.config` ([ADR 0044](../adr/0044-file-storage-module.md), [ADR 0035](../adr/0035-template-switches-by-engine-conditionals.md)).

It owns:

- the `files` schema (`FileObjects`, its outbox) and the blobs under `Files:Local:RootPath`;
- the upload, the type check by content, the scan seam, image processing, downloads with Range support, delete, the administrators' list and the cleanup job;
- two things in `TemplateName.Modules.Files.Contracts` for other modules: `IFileDirectory`, to check a file a user wants to attach, and `FileDeletedIntegrationEvent`.

It deliberately does not do: signed or public links, sharing a file with another user, chunked, resumable or direct-to-storage uploads, Azure Blob or S3 storage, video processing beyond one poster frame (no transcoding, duration or other metadata, animated previews, backfill of old videos or regenerate endpoint, [Video thumbnails](#video-thumbnails)), a real virus scanner, deduplication, reference counting or tenancy. Each is a later spec behind the same interfaces.

It references no other module. Other modules never read its tables: they store a file's id and ask `IFileDirectory` ([Attaching a file in your module](#attaching-a-file-in-your-module)).

## Endpoints

| Route | Who | Behaviour |
|---|---|---|
| `POST /api/v1/files` | any signed-in user (no permission), rate limit `files-upload` (30 a minute per user) | `multipart/form-data` with one file part (`Content-Disposition` with `filename*` or `filename`); 201 `{ id, status: "Scanning" }` with `Location: /api/v1/files/{id}`; 400 `files.malformed_upload`, 413 `files.too_large`, 415 `files.type_not_allowed` or `files.content_mismatch`, 409 `files.quota_exceeded`, 429 |
| `GET /api/v1/files` | any signed-in user | 200: the caller's own files, newest first: `CursorPage<FileListItemResponse>` (ADR 0010; `pageSize`, `cursor`, `sort` of `createdAt` (default `-createdAt`), `sizeBytes` or `fileName`, `includeTotalCount`); 400 `validation.failed` |
| `GET /api/v1/files/{id:guid}` | the owner | 200 `FileResponse`: id, file name, detected content type, kind, status, size, SHA-256, width and height (images), whether there is a thumbnail, created at; clients poll it for the status after an upload; 404 `files.not_found` |
| `GET /api/v1/files/{id:guid}/content` | the owner | 200 or 206: the stored bytes; 304 on a matching `If-None-Match`; 416 for a range past the end; 409 `files.not_available` while `Scanning` or `Quarantined`; 404 `files.not_found`; `?inline=true` (see [Downloads](#downloads)) |
| `GET /api/v1/files/{id:guid}/thumbnail` | the owner | 200 or 206: the thumbnail (`image/webp`) of an image, or of a video that got a poster frame ([Video thumbnails](#video-thumbnails)), always `inline`; 304 on a matching `If-None-Match`; 416 for a range past the end; 409 `files.not_available` while `Scanning` or `Quarantined`, checked first, so a `Scanning` document or video answers 409 too; 404 `files.not_found` when an available file has no thumbnail (every document, and every video that got no poster) |
| `DELETE /api/v1/files/{id:guid}` | the owner, or a holder of `files.files.delete` | soft delete; 204 with no body; 404 `files.not_found` for anyone else, for a missing file and for one already deleted (see below) |
| `GET /api/v1/admin/files` | `files.files.view` | 200: every user's files, the same paging and sorts, with the filters `ownerUserId` and `status`; each item adds `ownerUserId`; 400 `validation.failed`, 403 |

The routes are `GET`, `POST` and `DELETE` only: `HEAD /api/v1/files/{id}/content` answers 405, so a client that wants the size asks the metadata route.

### Upload

The upload is streamed: the body is read with `MultipartReader`, never through `Request.Form` or `IFormFile`, and the file part goes straight to the handler. **The file part is the first part whose `Content-Disposition` has a file name** (`filename*` or `filename`), whatever its field name; a client usually calls it `file`, but the name is not checked. Text fields before the file part are skipped (each at most 8 KiB, otherwise 400); anything after the first file part is not read, so **a second file part is ignored and only the first is stored**. Reading on after the stored file to refuse a second one would mean refusing an upload that is already saved, or buffering the first. A request that is not `multipart/form-data` with a boundary of at most 128 characters, that has no file part or a file part without a file name, or whose multipart body is cut off answers 400 `files.malformed_upload`; so does an empty file.

The endpoint raises its own request body limit to the largest `Files:Kinds:{Kind}:MaxBytes` plus 1 MiB for the multipart framing, and answers 413 `files.too_large` before reading the body when `Content-Length` is larger than that. The global `Kestrel:Limits:MaxRequestBodySize` (10 MiB) stays for every other endpoint. The per-kind limit is enforced on the bytes received, whatever `Content-Length` says. In front of the application, IIS and a reverse proxy have limits of their own ([Storage root and deployment](#storage-root-and-deployment)).

The handler (`UploadFileCommandHandler`), in order:

1. Reads the first 512 bytes and checks the name and the bytes against the type policy ([Validation rules](#validation-rules)).
2. Refuses with 409 `files.quota_exceeded` when the owner already holds `Files:MaxBytesPerUser` or more ([Quota](#quota)).
3. Writes the bytes to a temporary key `tmp/{guid}` while counting them and computing SHA-256; past the kind's `MaxBytes` it stops and answers 413 `files.too_large`.
4. Refuses with 409 `files.quota_exceeded` when the owner's total plus this file's size is over the quota.
5. Moves the blob to its final key `{yyyy}/{MM}/{guid}` (UTC) and saves the row as `Scanning` with its `FileUploadedDomainEvent` in the outbox, in one save.

Any failure, exception or cancellation before the save deletes the temporary and the final blob. If the database commit succeeds but the response is lost after the blob was deleted (the save throws after committing), the file is quarantined and reclaimed by retention: processing finds no blob and quarantines it ([Background processing](#background-processing)). A crash between the move (step 5) and the save leaves a **final blob with no row**; the cleanup job's orphan sweep reclaims it ([Retention](#retention)). Moving first and saving second is deliberate: saving first would let the outbox handler run before the blob exists.

The endpoint is not idempotent: the idempotency middleware buffers and hashes the whole body, which would defeat streaming, so `Idempotency-Key` is ignored and a retry stores a second file, which its owner can delete.

### Validation rules

What a file is decides everything; the client's file name and `Content-Type` decide nothing but the extension. `FileTypePolicy` (`Application/Inspection/`) accepts a file only when three things agree:

1. **The extension** of the client's file name (the last one: `photo.png.exe` is `exe`), lower case.
2. **The module knows it.** A fixed table maps each extension the module can check to its kind, the content it must have and the content type it is stored and served as. An extension outside the table is refused with 415 `files.type_not_allowed` even when an operator lists it under `Files:Kinds`.
3. **The operator allows it.** The extension is listed under `Files:Kinds:{Kind}:Extensions`; otherwise 415 `files.type_not_allowed`.

Then the first bytes (`FileTypeSniffer`) must be the family the table names, or 415 `files.content_mismatch`:

| Extension | Kind | Content checked | Stored as | Allowed by default |
|---|---|---|---|---|
| `jpg`, `jpeg` | Image | JPEG signature | `image/jpeg` | `jpg` only |
| `png` | Image | PNG signature | `image/png` | yes |
| `webp` | Image | RIFF `WEBP` | `image/webp` | yes |
| `gif` | Image | `GIF87a` or `GIF89a` | `image/gif` | yes |
| `pdf` | Document | `%PDF-` | `application/pdf` | yes |
| `docx` | Document | the zip signature | the Word media type | yes |
| `xlsx` | Document | the zip signature | the Excel media type | yes |
| `csv` | Document | strict UTF-8 text with no control characters but tab, LF, form feed and CR | `text/csv` | yes |
| `txt` | Document | the same | `text/plain` | yes |
| `mp4` | Video | an ISO-BMFF `ftyp` box | `video/mp4` | yes |
| `webm` | Video | the EBML signature | `video/webm` | yes |

`svg`, `svgz`, `html`, `htm` and `xhtml` can carry script a browser runs, so they are not in the table and the host refuses to start when `Files:Kinds` lists one. Signatures are checked before the text check, so a file that starts like an image is never accepted as text. The checks are about what the bytes start with, not a full parse: see [Known limits](#known-limits).

The stored file name is the client's name sanitised for display (control characters, path separators and characters Windows refuses replaced, cut to 255 characters); it is never part of a storage key.

### Downloads

A download (content or thumbnail) is sent with:

- `Content-Type`: the type the module detected, never the one the client declared; a thumbnail is `image/webp`.
- `X-Content-Type-Options: nosniff`, set by the endpoint itself as well as by the host's security headers.
- `ETag`: the quoted SHA-256 of the stored bytes, which never change; the thumbnail's is the same value followed by `:thumb`. A matching `If-None-Match` answers 304. `Cache-Control: private, no-cache`, so a browser keeps a copy but checks the tag before using it.
- `Accept-Ranges: bytes`. One byte range answers 206 with `Content-Range` (a range ending past the end is cut to the last byte); a range starting past the end answers 416 with `Content-Range: bytes */{length}`. A malformed range, a range in another unit and a request for several ranges get the whole file with 200: ASP.NET Core serves single ranges only, never `multipart/byteranges`.
- `Content-Disposition: attachment` with the stored file name in `filename*` (RFC 5987, UTF-8) and an ASCII `filename` fallback in which anything outside printable ASCII, quotes and backslashes become `_` (RFC 6266), so no name can break the header. `?inline=true` gives `inline` for an image, a video or a document whose detected type is exactly `application/pdf`; any other file stays an attachment, so a browser never renders a text, CSV or Office file as a page of the API's origin.

**Inline PDFs have no sandbox.** An inline PDF is rendered by the browser's PDF viewer **from the API's origin**, and the response carries no `Content-Security-Policy: sandbox`, because a sandbox stops the built-in PDF viewers of Chrome and Firefox from rendering at all. The viewers do not run a PDF's scripts against the page's origin, but this rests on the browser. Whether to sandbox anyway, or to serve inline files from a separate origin, is an open decision for the owner; until then a project that does not need inline PDFs can stop asking for `?inline=true`.

**Video in a browser.** Files are private and every route needs the bearer token, which a `<video src>` or `<img src>` element cannot send. A web client fetches the bytes with the header and plays a blob URL (which loses streaming), or waits for signed links, the planned follow-up ([ADR 0044](../adr/0044-file-storage-module.md)). Native clients send the header and get Range support as above.

A row that is `Available` but whose blob is missing from the store is a storage fault: it is logged at error level and answered with 404 `files.not_found`, not 500. The stream is opened per request and disposed by the result whatever it answers (200, 206, 304 or 416).

### Who sees what

The owner routes need only a signed-in user. A file that belongs to someone else, that is deleted or that never existed answers the same 404 `files.not_found` on the metadata, the content and the thumbnail, never 403, so an id's existence is not disclosed. The owner is a condition of every query, not a check after loading, and every read filters `IsDeleted = 0` itself (Dapper, ADR 0006). The storage keys are never returned. `kind` and `status` are the names of `FileKind` (`Image`, `Document`, `Video`) and `FileStatus` (`Scanning`, `Available`, `Quarantined`).

A delete (`DeleteFileCommandHandler`) is allowed for the file's owner without any permission check, and for another caller only when `IPermissionChecker` says they hold `files.files.delete`. The file is loaded through the repository, which respects the soft-delete filter, so a deleted file is never found again: a second `DELETE` is 404. A caller who is neither the owner nor a permission holder gets the same 404 `files.not_found` as for an id that never existed, never 403. The handler calls `FileObject.MarkDeleted()` (which raises `FileDeletedDomainEvent`), `IFileObjectRepository.Remove` (the soft-delete interceptor sets `IsDeleted`, `DeletedAt` and `DeletedBy`) and saves once; the row leaves the owner's quota and every read at once. The blobs are not touched: the cleanup job reclaims them after the retention period. The audit trail records a `SoftDeleted` change set for the file (its `Changes` are empty: the soft-delete columns are not audited fields).

### Permissions

Codes are `files.{resource}.{action}`. `FilesPermissionSource` (`Application/FilesPermissionSource.cs`, constants in `Application/FilesPermissions.cs`) declares them in module `files`; the Auth module's seeder syncs them into `auth.Permissions` like every module's ([Auth: Permissions](auth.md#permissions)). Neither is flagged `AdminDefault`, so only `SuperAdmin` holds them until an administrator grants them to another role. Uploading, listing, reading and deleting one's own files need no permission.

| Code | Allows | Route | `Admin` default |
|---|---|---|---|
| `files.files.view` | List every user's files and read their details. | `GET /api/v1/admin/files` | no |
| `files.files.delete` | Delete a file another user uploaded. | `DELETE /api/v1/files/{id:guid}` | no |

### Quota

`Files:MaxBytesPerUser` (1 GiB by default) bounds the sum of `SizeBytes` over the owner's files that are not deleted, whatever their status. An upload is refused with 409 `files.quota_exceeded` **before anything is written** when the owner is already at or over the quota, and **after the bytes are counted** when the owner's total plus this file's size would exceed it (the blob is then deleted). A deleted file stops counting at once, before the cleanup job removes its blob.

The check is not a lock: two uploads of one user that run at the same time each see the total without the other, so together they can overshoot the quota by up to one file (at most the largest kind cap). The size checked is the size received; image processing can make the stored image larger afterwards ([Image processing](#image-processing)).

## Domain model

`FileObject` (`Domain/Files/FileObject.cs`) is the aggregate, `[Audited]`. Its key is generated by the application (an ordered sequential GUID, `ValueGeneratedNever()`), as auditing requires; `StorageKey`, `ThumbnailStorageKey` and the columns with a database default carry `[AuditIgnore]`.

```mermaid
stateDiagram-v2
    [*] --> Scanning: upload saved (FileUploadedDomainEvent)
    Scanning --> Available: clean, image processed
    Scanning --> Quarantined: infected, over MaxPixels or undecodable
    Available --> [*]: delete (soft) and later purge
    Quarantined --> [*]: purge after Retention:Quarantined
    Scanning --> [*]: delete (soft)
```

There is no `Uploading` status: the row is inserted only after the blob is complete, so a failed request leaves no row. A delete is the soft-delete flag (`IsDeleted`), not a status, and `MarkDeleted` raises `FileDeletedDomainEvent` once. `MarkAvailable` and `MarkQuarantined` are allowed only from `Scanning`; from any other status they fail with `files.not_scanning`, which the processing handler treats as "already done".

## Image processing

Images are processed after the upload, by the outbox handler ([Background processing](#background-processing)), with SkiaSharp (`Infrastructure/Processing/ImageProcessor.cs`, MIT, ADR 0044):

- The dimensions are read from the header. An image over `Files:Images:MaxPixels` is quarantined before any pixel is decoded, and so is an image that does not decode (a truncated image included).
- JPEG, PNG and WebP are decoded **into sRGB**, converted from any embedded colour profile, with the **EXIF orientation applied** (all eight values). They are then encoded again **in their own format** (JPEG and WebP at quality 90). This drops EXIF (location, camera), XMP, the original ICC profile, comments and any bytes after the image's end. The JPEG and WebP encoders write a small sRGB profile of their own.
- An **animated WebP or APNG is flattened to its first frame**; only a GIF keeps its animation.
- A **GIF is kept as uploaded**, because Skia cannot encode GIF and a change of type would break animation. Only its first frame is decoded, to prove it is an image. Its metadata and any trailing bytes are **not** stripped.
- **Re-encoding can make a file larger** (a palette PNG becomes RGBA, a lossless WebP becomes lossy at quality 90), so the stored size may exceed the kind's `MaxBytes` or take the owner past the quota; both are checked only at upload. The row's size and SHA-256 are those of the bytes actually stored.
- Every image gets a **WebP thumbnail** (`image/webp`) at most `Files:Images:ThumbnailLongEdge` (320) on its longer side. A smaller image is never scaled up.

**Memory.** A decode holds the whole bitmap at 4 bytes a pixel: about **200 MB** for an image at the default `Files:Images:MaxPixels` (50,000,000), and about **400 MB** when the EXIF orientation needs a rotated copy, per image being processed. On a small host (a container with 512 MB or 1 GB), lower `Files:Images:MaxPixels` (25,000,000 halves it; a 12-megapixel phone photo is 12,000,000).

The thumbnail is written under a new key. The re-encoded image then replaces the original under the file's own key. A retry after that overwrite but before the save re-encodes the already re-encoded bytes (a second lossy pass for JPEG and WebP). A quarantined file's blob stays until the retention sweep.

## Video thumbnails

When the project installs ffmpeg and sets `Files:Video:FfmpegPath`, a newly uploaded MP4 or WebM gets a thumbnail: one still frame from the video, turned into the same WebP thumbnail an image gets (`image/webp`, at most `Files:Images:ThumbnailLongEdge` on the longer side) and served from `GET /api/v1/files/{id}/thumbnail`. `hasThumbnail` is then `true`. The video's own bytes, size and SHA-256 are never touched, and its `width` and `height` stay `null`, because the frame is scaled down before it is used and its size is not the video's. The decision and the alternatives are in [ADR 0045](../adr/0045-video-poster-with-ffmpeg.md).

**It is off by default.** While `Files:Video:FfmpegPath` is empty a no-op generator is registered and nothing changes: a video ends `Available` with no thumbnail, as before. The template ships no ffmpeg and never looks one up through `PATH`: the project installs it and names it by absolute path ([Docker](../deployment/docker.md#video-thumbnails-ffmpeg), [IIS](../deployment/iis.md#video-thumbnails-ffmpeg), [checklist](../deployment/production-checklist.md#file-storage)).

### From upload to thumbnail

1. The upload is stored and saved `Scanning` as for every file ([Upload](#upload)).
2. The outbox handler `FileUploadedDomainEventHandler` checks the file is still `Scanning` and its blob exists, and runs the scanner, all as before ([Background processing](#background-processing)).
3. For a video it asks `IVideoPosterGenerator` (Application) for a still. With ffmpeg off the answer is "none".
4. With ffmpeg on, `FfmpegVideoPosterGenerator` (Infrastructure) gets the blob's path from the local store (`ILocalFilePathResolver`) and reads the video in place. A storage that cannot give a local path (none ships today; the local store can) would make it copy the blob to a temporary file first and delete the copy afterwards. It runs ffmpeg ([the command line](#the-ffmpeg-command-line)) for one frame at `Files:Video:PosterOffset`. When that run ends with exit code 0 and no bytes (the video is shorter than the offset, or the frame at the offset is damaged) and the offset is more than zero, it runs once more at offset 0; at offset 0 there is no retry.
5. The output must start with the PNG signature and stay within `Files:Video:MaxFrameBytes`. The existing `IImageProcessor` re-encodes it (sRGB, the pixel cap) and only its WebP thumbnail is kept; it is stored under a new key and the video becomes `Available` with `ThumbnailStorageKey` set in one save. If that save fails the thumbnail is deleted again, as for images.

The video stays `Scanning` while this runs: up to `Files:Video:Timeout` for each of its (at most two) ffmpeg runs, plus up to 10 seconds after each kill for the process tree to end, on top of the polling delay of the outbox. All of it happens inside the outbox's claim, which is bound by `Outbox:LeaseDuration` (see [The timeout and the outbox lease](#the-timeout-and-the-outbox-lease)).

### The ffmpeg command line

One element per argument, started through `ProcessStartInfo.ArgumentList` (the single quotes belong to the filter's syntax; no shell is involved):

```text
-nostdin -hide_banner -loglevel error -protocol_whitelist file -ss <offset> -f <demuxer> -i <path>
-frames:v 1 -an -sn -dn
-vf scale=w='min(1280,iw)':h='min(1280,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2
-f image2pipe -c:v png pipe:1
```

`<demuxer>` is `mov` for `video/mp4` and `matroska` for `video/webm`, from the type the module detected, never the client's. `-protocol_whitelist`, `-f` and `-ss` come before `-i`, where they apply to the input (`-ss` there is a fast keyframe seek). Neither side of the frame exceeds 1280 px, it is never scaled up and both sides are even. The template measured this list on ffmpeg 9.1, on Windows and with a static Linux build as the non-root user of the chiseled image (the figures are in the spec's "Measured" section).

### When it fails

A poster is a preview, so it never blocks or condemns the video:

- A failed or empty poster leaves the video `Available` with no thumbnail and logs one warning with the file id ([Observability](#observability)). "Failed" means ffmpeg is missing or cannot start, exits non-zero, passes the timeout, writes more than `Files:Video:MaxFrameBytes`, writes something that is not a PNG or nothing at all after the retry, or the image processor cannot decode the frame or finds it over the pixel cap. The video is not quarantined for this and nothing is retried.
- **Only cancellation propagates.** When the host shuts down while ffmpeg runs, the process tree is killed and `OperationCanceledException` leaves the handler, so the outbox retries the message later.
- A storage or database failure while writing the thumbnail or saving the row is not a poster failure: it throws, the thumbnail is deleted and the outbox retries, as for images.
- **New uploads only.** A video uploaded before the path was set stays without a thumbnail: there is no backfill job and no regenerate endpoint.
- No API, error code or database change: a poster failure is never shown to the user.

### Startup check

When `Files:Video:FfmpegPath` is set, `FfmpegStartupCheck` runs at start and the host **refuses to start** unless the (trimmed) path is an existing file and `ffmpeg -version` runs and exits 0 within 10 seconds; the error names `Files:Video:FfmpegPath`. A typo or a missing install surfaces at the deploy, not at the first upload. It is a hosted service, so `migrate` (which never starts the host) is not subject to it. The `Files:Video:*` options are validated on start like the other `Files` options ([`services/api.md`](../services/api.md#files)).

### Security

The upload is untrusted and ffmpeg is a large native program that parses it, so the step is built to give a hostile file as little as possible:

- **The format is forced and only `file` is opened.** Without a forced demuxer, an uploaded text file made ffmpeg 9.1 read another local file through its `ffconcat` demuxer (under any name), or through an HLS playlist (named `.m3u8`; storage keys have no extension, so only the concat route was open there). With `-f mov` or `-f matroska` every such playlist, concat and `http://` fixture failed on Windows and Linux, with and without `-protocol_whitelist file`; the whitelist is defence in depth that keeps the rule independent of the build's default.
- **No shell, no inherited secrets.** Arguments go through `ArgumentList`; the environment is cleared (ffmpeg needs none on Windows, measured; the static Linux build was not tried with a fully empty one); standard input is closed; the working folder is a fresh empty temporary folder, deleted afterwards; the priority is `BelowNormal`.
- **Hard limits.** The whole process tree is killed at `Files:Video:Timeout`, at the output cap and on cancellation; standard output is capped at `Files:Video:MaxFrameBytes` and must start with the PNG signature; standard error is read, capped at 4 KiB, and reaches the log only as one short line with control, separator and format characters replaced.
- **Failure costs the video its thumbnail only.** The existing pixel cap applies to the frame before it is decoded.
- **The process runs with the API's own permissions.** The template applies no seccomp profile or container sandbox, so run the API under a low-privilege account, keep ffmpeg updated, and treat the setting as opt-in ([deployment notes](../deployment/production-checklist.md#file-storage)).

### Known limits

- **The forced demuxer does not close every read-another-file route.** It blocks the playlist, concat and network inputs that were measured. The template does not claim more: an MP4 can carry a data reference (`dref`) that names another local file, and ffmpeg's `enable_drefs` option, which follows it, is off by default and not turned on here, but this route was not tested. The process can read anything the API's account can read; that is why the account must be low-privilege.
- **Symlinks and junctions inside the root are followed.** The key is shape-checked and the path must lie inside the root by name, but a link someone places inside the storage root is followed, so ffmpeg would read what it points to, as every storage operation does ([Storage root and deployment](#storage-root-and-deployment)). Keep write access to the root to the application identity and administrators.
- **Native parser of untrusted video.** An ffmpeg vulnerability in the MP4 or WebM demuxers or the decoders is the residual risk. Keep ffmpeg updated; the template does not update it.
- **The temporary copy costs disk.** When the storage gives no local path, the whole video is copied to the system temp folder first: up to `Files:Kinds:Video:MaxBytes` (500 MiB by default) for each video processed at the same time. The local store does not need it.
- **A process that survives the kill could leave a folder behind.** Each run uses a folder `TemplateName.Ffmpeg-*` in the system temp folder; it is deleted after the run, but a program that outlived the kill could keep it, and nothing sweeps them. The kill waits at most 10 seconds for the tree to end.
- **A short clip.** A video shorter than `Files:Video:PosterOffset` is retried at offset 0 and normally gets its first frame; with an offset of `00:00:00` there is no retry.
- **The timeout is 30 seconds by default** for each run, and `Files:Video:Timeout` may not exceed 5 minutes (the host refuses to start above it). A run that takes longer is killed and the video then has no thumbnail. Before you raise it, read the next section: the timeout is bounded by the outbox lease.
- **ffmpeg's memory is not capped.** The template limits ffmpeg's time (`Files:Video:Timeout`), standard output (`Files:Video:MaxFrameBytes`) and standard error, and nothing else. The pixel cap of `IImageProcessor` applies only to the frame ffmpeg has already decoded and scaled, so it says nothing about what ffmpeg itself needs to decode the video, which a large keyframe can make large (the template did not measure how large). Put the limit on the host: a container memory limit, and on IIS the application pool's private memory limit, sized for a large keyframe ([checklist](../deployment/production-checklist.md#file-storage)); a run that goes over is killed by the host and the video has no thumbnail. `-max_pixels` and `-threads 1` were not measured and are not in the command line; they are possible future hardening.
- **No licence is shipped.** The measured ffmpeg builds were GPL (`--enable-gpl --enable-version3`); a build may be LGPL or GPL. The template does not ship ffmpeg: the project checks the terms of the build it distributes ([deployment notes](../deployment/production-checklist.md#file-storage)).

### The timeout and the outbox lease

The poster runs inside the outbox handler, and the dispatcher claims a whole batch of messages (`Outbox:BatchSize`, 20 by default) under one lease of `Outbox:LeaseDuration` (one minute by default; the setting is shared by every module's outbox). One video can take up to two runs of `Files:Video:Timeout`, each followed by up to 10 seconds of waiting for the process tree to end: in the worst case `2 x Timeout + 20 s`, which is 80 seconds with the default timeout and so already more than the default lease. A typical poster took under a second where it was measured, so the worst case needs a video that makes ffmpeg time out on both runs. What happens when a run outlasts the lease:

- **Duplicate processing across instances.** `FileObject` has no concurrency token. Once the lease is over, another instance can claim the same message and process the video again while the first still works on it; both save, the last save wins and the other thumbnail blob is left without a row until the cleanup job's orphan sweep removes it ([Retention](#retention)). The video's own bytes are never touched, so the result is a correct file and one wasted blob.
- **Head-of-line delay.** A slow video holds the rest of its batch: the dispatcher stops at the first message whose lease has run out and the others wait for a later claim.

The template validates the ceiling (5 minutes) and does **not** check the timeout against `Outbox:LeaseDuration`: the default timeout does not fit the default lease in the worst case, so such a check would refuse the shipped defaults whenever ffmpeg is turned on, and the lease is shared by every module. Keep `2 x Files:Video:Timeout + 20 s` below `Outbox:LeaseDuration` yourself: lower the timeout (15 seconds fits the default lease), or raise `Outbox:LeaseDuration` knowing that a crashed instance's messages then wait that long before another instance retries them, for every module.

## Attaching a file in your module

A module that lets its users attach a file (a profile picture, a receipt on an expense) references `TemplateName.Modules.Files.Contracts` only, never the Files module, and never reads the `files` schema.

1. **Upload first.** The client uploads through `POST /api/v1/files`, polls `GET /api/v1/files/{id}` until `status` is `Available`, then sends your endpoint the `id`.
2. **Check it and store only the id.** Your handler asks `IFileDirectory` and stores the `FileId` (and whatever of the descriptor it wants to show) in its own table:

   ```csharp
   internal sealed class AttachReceiptCommandHandler(IFileDirectory files, ICurrentUser currentUser, ...)
       : ICommandHandler<AttachReceiptCommand>
   {
       public async Task<Result> HandleAsync(AttachReceiptCommand command, CancellationToken cancellationToken)
       {
           var file = await files.GetUsableAsync(command.FileId, currentUser.UserId!.Value, cancellationToken);
           if (file.IsFailure)
           {
               return file.Error; // files.not_found: missing, deleted, someone else's, Scanning or Quarantined
           }

           expense.AttachReceipt(file.Value.Id, file.Value.FileName);
           ...
       }
   }
   ```

   `GetUsableAsync(Guid fileId, Guid requestingUserId, CancellationToken)` answers `FileDescriptor(Id, FileName, ContentType, SizeBytes)` only while the file exists, is not deleted, belongs to `requestingUserId` and is `Available`. Every other case is the same failure `files.not_found`, so the lookup is no oracle for another user's ids or for a file's processing state. `FileName` is the sanitised stored name, `ContentType` the detected type. `FileDirectory` (`Application/FileDirectory.cs`) reads with Dapper and filters `IsDeleted = 0` itself (ADR 0006).
3. **Serve it through Files.** Your clients download through `GET /api/v1/files/{id}/content`, which only the owner may call. A module whose users must see each other's attachments needs a sharing rule the Files module does not have yet; do not copy the bytes.
4. **Handle the delete.** There is no reference counting: deleting a file does not ask who attached it. Handle `FileDeletedIntegrationEvent(Id, OccurredAt, FileId, OwnerUserId)` with an `IIntegrationEventHandler<FileDeletedIntegrationEvent>` that clears your reference, **idempotently**: record the event in your module's inbox (`Inbox<TContext>`, ADR 0018) in the same save as the change, and make the change harmless to repeat (clearing an id that is already clear does nothing). Delivery is at least once, and **two concurrent first deletes of one file can each raise an event**, with different `Id`s, because `FileObject` has no concurrency token; the inbox cannot dedupe those two, so the handler itself must be idempotent.

## Error codes

| Code | HTTP | `params` | Message (en) |
|---|---|---|---|
| `files.too_large` | 413 | — | The file is larger than the size allowed for its type. |
| `files.type_not_allowed` | 415 | — | This type of file is not allowed. |
| `files.content_mismatch` | 415 | — | The content of the file does not match its file name extension. |
| `files.malformed_upload` | 400 | — | The upload must contain a non-empty file. |
| `files.quota_exceeded` | 409 | — | Storing this file would exceed your storage quota. |
| `files.not_available` | 409 | — | The file is not available. |
| `files.not_scanning` | 409 | — | The file is no longer being processed. |
| `files.not_found` | 404 | `id` | File '{id}' was not found. |

The codes are declared in `Domain/Files/FileErrors.cs`. Their messages are in `Resources/FilesErrorMessages.resx` (English) with `FilesErrorMessages.ms.resx` and `FilesErrorMessages.zh-Hans.resx` (drafts awaiting native review). `files.not_scanning` is a processing step meeting a file that is no longer `Scanning`; it is not returned to a caller of the upload. 413 and 415 come from `ErrorType.PayloadTooLarge` and `ErrorType.UnsupportedMediaType` (SharedKernel, mapped in `Web.Common`).

## Events

| Event | Kind | Raised when | Handlers |
|---|---|---|---|
| `FileUploadedDomainEvent(FileId)` | Domain | An upload is saved (`FileObject.Create`) | `FileUploadedDomainEventHandler`: scans, re-encodes and thumbnails the file (see [Background processing](#background-processing)) |
| `FileDeletedDomainEvent(FileId, OwnerUserId)` | Domain | `FileObject.MarkDeleted`, from the delete endpoint; a deleted file is never loaded again, but two concurrent first deletes can each raise one | `FileDeletedDomainEventHandler`: publishes `FileDeletedIntegrationEvent` |
| `FileDeletedIntegrationEvent(Id, OccurredAt, FileId, OwnerUserId)` | Integration (`TemplateName.Modules.Files.Contracts`) | The outbox runs the handler above; `Id` and `OccurredAt` are the outbox message's (ADR 0018), so a retry republishes the same id | Whichever module attached the file ([recipe](#attaching-a-file-in-your-module)); none consumes it yet |

Like every module with an outbox, the module's outbox publishes the audit trail's `EntityChangesRecordedIntegrationEvent` for `FileObject` changes (ADR 0030).

## Configuration

Section `Files`, validated on start ([`services/api.md`](../services/api.md#files) has the validation rules); every default but the root is in `appsettings.json`.

| Key | Default | Purpose |
|---|---|---|
| `Files:Provider` | `local` | The storage provider; the file system is the only one. |
| `Files:Local:RootPath` | empty | The absolute folder of the blobs, outside the site and the content root ([Storage root and deployment](#storage-root-and-deployment)). Empty in Development and Testing means `{temp}/TemplateName.Files`, created on start; required elsewhere. |
| `Files:Kinds:Image:Extensions` | `jpg`, `png`, `webp`, `gif` | Image extensions allowed; each must also be in the module's table ([Validation rules](#validation-rules)). |
| `Files:Kinds:Image:MaxBytes` | `10485760` (10 MiB) | The largest image. |
| `Files:Kinds:Document:Extensions` | `pdf`, `docx`, `xlsx`, `csv`, `txt` | Document extensions allowed. |
| `Files:Kinds:Document:MaxBytes` | `26214400` (25 MiB) | The largest document. |
| `Files:Kinds:Video:Extensions` | `mp4`, `webm` | Video extensions allowed. |
| `Files:Kinds:Video:MaxBytes` | `524288000` (500 MiB) | The largest video. The largest cap of all kinds plus 1 MiB is the upload route's body limit, and the IIS limit in `web.config` must follow it. |
| `Files:Images:MaxPixels` | `50000000` | The most pixels an image may have; larger is quarantined before decoding. Lower it on small hosts ([memory](#image-processing)). |
| `Files:Images:ThumbnailLongEdge` | `320` | The longer side of a thumbnail, in pixels. |
| `Files:Video:FfmpegPath` | empty (off) | The absolute path of an ffmpeg program the project installed; empty turns video thumbnails off. Never looked up through `PATH`; the template ships none ([Video thumbnails](#video-thumbnails)). |
| `Files:Video:Timeout` | `00:00:30` | How long one ffmpeg run may take before its whole process tree is killed; greater than zero and at most `00:05:00`. A video gets up to two runs inside one outbox claim, so keep `2 x Timeout + 20 s` below `Outbox:LeaseDuration` ([The timeout and the outbox lease](#the-timeout-and-the-outbox-lease)). |
| `Files:Video:PosterOffset` | `00:00:01` | How far into the video the poster frame is taken; `00:00:00` takes the first frame. |
| `Files:Video:MaxFrameBytes` | `16777216` (16 MiB) | The most bytes ffmpeg may write as the frame; more is a failed run. |
| `Files:MaxBytesPerUser` | `1073741824` (1 GiB) | The [quota](#quota). |
| `Files:Retention:Deleted` | `30.00:00:00` | How long a deleted file's blobs and row are kept; zero turns that step off. |
| `Files:Retention:Quarantined` | `30.00:00:00` | How long a quarantined file is kept; zero turns that step off. |
| `Jobs:FilesCleanup:Enabled`, `:Interval` | `true`, daily | The cleanup job ([Retention](#retention)); `false` stops all of it. |
| `Jobs:FilesOutboxCleanup:Enabled`, `:Interval` | `true`, daily | The module's outbox cleanup (`Retention:Outbox`), as for every module with an outbox ([infrastructure-common](../building-blocks/infrastructure-common.md#cleanup-jobs)). |

The upload rate limit (`files-upload`, 30 a minute per user) has no setting ([`services/api.md`](../services/api.md#ratelimiting)).

## Data

Schema `files`, context `FilesDbContext`, migrations in `Infrastructure/Persistence/Migrations/`: `InitialFiles` (the table, its unique `StorageKey` and `Status` indexes, the owner's newest-first list index `(OwnerUserId, CreatedAt, Id)`, the outbox) and `AddFileListIndexes` (the five other list indexes and the filtered unique index on `ThumbnailStorageKey`).

| Table | Purpose | Indexes |
|---|---|---|
| `FileObjects` | One row per stored file: `Id`, `OwnerUserId`, `StorageKey` (200), `OriginalFileName` (255, sanitised, display only), `DeclaredContentType` (255, null when unusable), `DetectedContentType` (255), `Kind` and `Status` (`tinyint`), `SizeBytes`, `ChecksumSha256` (64, hex), `ThumbnailStorageKey` (200, null), `Width` and `Height` (null), the audit columns and the soft-delete columns | unique `StorageKey`; unique `ThumbnailStorageKey` where it is not null (a thumbnail belongs to one file; it also serves the orphan sweep's lookup); `Status`; for the owner's list `(OwnerUserId, CreatedAt, Id)`, `(OwnerUserId, SizeBytes, Id)`, `(OwnerUserId, OriginalFileName, Id)`; for the administrators' unfiltered list `(CreatedAt, Id)`, `(SizeBytes, Id)`, `(OriginalFileName, Id)` |
| `OutboxMessages`, `OutboxMessageConsumers` | The module's outbox (ADR 0007) | as in every module |

Each list sort has an index ending in `(Column, Id)`, like the keyset (ADR 0010). The three unfiltered ones serve only the administrators' list; if write cost matters more than that list, they are the ones to drop. The cleanup job's lookups of deleted and quarantined rows have no index of their own; a filtered index on `(IsDeleted, DeletedAt)` is the option if they grow slow.

Blobs live outside the database: the original under `{yyyy}/{MM}/{guid}`, its thumbnail under another key of the same shape, uploads in flight under `tmp/{guid}`, and half-written files in the root's `.partial` folder until they are complete. Keys are generated, never built from a client value. **A database backup does not contain the files**; back the storage root up as well ([Storage root and deployment](#storage-root-and-deployment)).

## Background processing

`FileUploadedDomainEventHandler` (`Application/Processing/`) runs from the Files outbox after an upload is saved, so a file stays `Scanning` for about one outbox polling interval (`Outbox:PollingInterval`, 5 seconds) plus the processing time. Delivery is at least once, so it does nothing to a file that is deleted or no longer `Scanning`. It passes the blob to `IFileScanner`; an `Infected` verdict quarantines the file. A document then becomes `Available` with its bytes untouched; so does a video, after the optional poster step ([Video thumbnails](#video-thumbnails)), which never changes the video's bytes. An image goes to `IImageProcessor` ([Image processing](#image-processing)); its new size, SHA-256 and dimensions are saved with `Available`. A file whose blob is missing (the ambiguous commit in [Upload](#upload)) is quarantined with a warning instead of being retried. Any other failure throws, and the outbox retries.

The default scanner, `PassThroughFileScanner`, reports every file clean. A project plugs a real scanner in by replacing the `IFileScanner` registration after `AddFilesModule`.

### Retention

`FilesCleanupJob` (`Infrastructure/Retention/`) is the recurring job `FilesCleanup` (daily; `Jobs:FilesCleanup:Enabled` and `:Interval` as for every job, ADR 0026). Each run takes these steps in order:

1. **Deleted files.** A soft-deleted row whose `DeletedAt` is more than `Files:Retention:Deleted` ago loses its blob and its thumbnail, then the row itself is deleted. Zero skips the step.
2. **Quarantined files.** The same for a quarantined row (not deleted) whose `UpdatedAt`, the moment it was quarantined, else its `CreatedAt`, is more than `Files:Retention:Quarantined` ago. Zero skips the step.
3. **Abandoned uploads.** Blobs under `tmp/` last written more than a day ago go (an upload moves its blob out within seconds).
4. **Partial writes.** Files in the root's `.partial` folder older than a day go (`IFileStorage.PurgePartialsAsync`); nothing else in the root is touched.
5. **Orphan blobs.** A crash or a failed cleanup between an upload's move and its save leaves a final blob with no row. The job lists the blobs of the current month and the two before it (`yyyy/MM`, UTC) that are more than a day old, looks each batch of at most 200 keys up, and deletes only a blob that no row, deleted or not, names as its `StorageKey` or its `ThumbnailStorageKey`. A thumbnail is owned only through `ThumbnailStorageKey`; nothing else may write under the root. An orphan in an older month is never reclaimed; remove it by hand if it matters. Because the sweep deletes whatever the **connected** database does not name, a root paired with the wrong database would lose real uploads, so three brakes hold it back:
   - **An empty table skips the step.** When `files.FileObjects` has no rows at all (deleted ones included), the step is skipped for the run with one warning: a freshly migrated or mistyped database would otherwise disown every blob.
   - **A mass of orphans stops the step.** Nothing is deleted until 200 keys have been examined in the run (a window with fewer keys is a small genuine orphan set and is cleaned up, so a small store is not protected). From then on, the share of unowned keys among all keys examined is checked after each lookup and before that lookup's orphans are deleted; once more than half are unowned, the step deletes nothing more for the run, logs one warning with the counts and the last `yyyy/MM` prefix, and keeps every blob not yet deleted.
   - **A per-run cap.** At most `Retention:BatchSize` x `Jobs:MaxBatchesPerRun` orphans are deleted in one run, the same budget as a row step; a larger backlog drains over later runs.

Zero in `Files:Retention:*` turns off only steps 1 and 2; steps 3 to 5 always run while the job is enabled. The row steps read `Retention:BatchSize` rows a batch in key order and run at most `Jobs:MaxBatchesPerRun` batches each, so a backlog drains over several runs (ADR 0028). Blobs go before their row: a blob delete that fails (other than a blob already gone) is logged and keeps the row for the next run, and the step goes on with the next row. **Each row step starts again at the lowest key every run**, so rows whose blob deletes keep failing (each failure is logged) can hold back the rows after them once they fill whole batches. The orphan sweep reads the whole three-month window every run, because a capped listing would keep reaching the same owned blobs first, so **its run time grows with the number of blobs in the window**. A purged row leaves no audit trail of its own (the delete bypasses the change tracker); its soft delete was recorded when it happened.

The module's outbox has its own daily `FilesOutboxCleanup`, like every module's ([infrastructure-common](../building-blocks/infrastructure-common.md#cleanup-jobs)).

## Storage root and deployment

`Files:Local:RootPath` is where the bytes live. Outside Development and Testing the host **refuses to start** (`FilesStorageStartupCheck`, the rule of ADR 0042) when it is missing, not an absolute path, overlapping the content root or not writable (a probe creates and deletes a file). `migrate` builds the host without starting it, so it needs no root. In Development and Testing an empty value means `{system temp}/TemplateName.Files`, which the host creates on start; a configured root is never created.

The readiness check `files-storage` (`Infrastructure/Storage/FilesStorageHealthCheck.cs`, tag `ready`, part of `/health/ready`) fails while the root does not exist or a probe file cannot be created and deleted in it. It never creates the root. The probe writes a file on every call; a load balancer polling every few seconds is fine.

- **IIS.** Put the root **outside the site folder**, for example `D:\AppData\api-files`: `deploy-iis.ps1` mirrors the publish folder over the site with `robocopy /MIR`, which would delete anything else in it. Grant the app pool identity (`IIS AppPool\<pool>`) Modify on the folder, and set `Files__Local__RootPath` as an app pool environment variable. The shipped `web.config` raises IIS's request limit for the upload route only ([`iis.md`](../deployment/iis.md#request-size-limits)): **when you raise a `Files:Kinds:*:MaxBytes` above 500 MiB, raise `maxAllowedContentLength` in `src/Host/TemplateName.Api/web.config` to the new largest cap plus 1,048,576 in the same change**, or IIS refuses larger uploads with 404.13 before the application sees them.
- **Docker.** The image has `/data/files`, owned by its non-root user. Mount a named volume there and set `Files__Local__RootPath=/data/files`; a new named volume starts as a copy of that folder, so the user can write to it. A bind mount from the host must be writable by UID 1654 (the image's `APP_UID`) ([`docker.md`](../deployment/docker.md#file-storage)).
- **Reverse proxy.** A proxy in front has its own body limit, often far below the upload limit (nginx's `client_max_body_size` defaults to 1 MB). Raise it for `/api/v1/files` to the largest cap plus 1 MiB, and raise the proxy's read timeouts for slow uploads of large videos.
- **A storage root belongs to exactly one database.** Never point two environments or two databases at one root (staging at the production share, two Development databases at the default temp root): the orphan sweep deletes every blob the connected database does not name, after one day. Its brakes ([Retention](#retention)) catch an empty table and a mass of unowned blobs, not a database that names at least half of the blobs, nor a window of fewer than 200 blobs (a small store, such as two Development databases sharing the default temp root, is not protected).
- **Several instances** must share one root (a network share or a shared volume) **and one database**, or a file uploaded through one instance is not found by another.
- **Backups.** The database backup does not hold the files. Back the root up on the same schedule and restore both together: **restoring a database backup means restoring the files volume to the same point in time.** A row without its blob answers 404 and is logged as a storage fault, and a blob without a row (an older database restored over a newer root) is swept as an orphan within three months unless the mass-orphan brake stops the sweep.
- **Disk space.** No total cap exists: each account may hold up to `Files:MaxBytesPerUser`, so watch the free space of the volume that holds the root.
- **Symlinks and junctions inside the root are not defended against.** Keys are generated and checked, so no request can name a path, but a link someone places inside the root is followed. Keep the folder's write access to the application identity and administrators.

## Observability

Log messages (all with the file id or key, never its contents or name):

| Level | Message | When |
|---|---|---|
| Error | `File {FileId} is available but its blob {StorageKey} is missing from the store` | A download of an `Available` file whose blob is gone (answered 404) |
| Warning | `Could not delete blob {StorageKey} of a failed upload` | Cleaning up after a refused or failed upload; the cleanup job retries |
| Warning | `File {FileId} was reported infected and is quarantined` | The scanner said `Infected` |
| Warning | `File {FileId} has no stored blob (its upload's save outcome was ambiguous) and is quarantined` | Processing found no blob for a `Scanning` file |
| Warning | `Image {FileId} could not be decoded and is quarantined` | A corrupt or truncated image |
| Warning | `Image {FileId} has more pixels than Files:Images:MaxPixels and is quarantined` | An image over the pixel limit |
| Warning | `Could not delete thumbnail {StorageKey} of a file whose processing failed` | A processing failure after the thumbnail was written (an image's or a video's) |
| Warning | `Video {FileId} could not get a poster and stays without a thumbnail: {Reason}` | Any poster failure: ffmpeg missing, not startable, crashed, timed out, wrote too much or not a PNG, gave no frame, or a frame the image processor could not decode; `{Reason}` is at most 200 characters, one line, and may carry a short sanitised piece of ffmpeg's own error text |
| Warning | `The poster frame of video {FileId} has more pixels than Files:Images:MaxPixels; the video stays without a thumbnail` | A frame over the pixel cap (only possible with a very low `MaxPixels`, since a frame is at most 1280 pixels a side) |
| Warning | `Could not delete the temporary copy of a video in {Folder}` | The poster step copied a video to the temp folder (storage without a local path) and could not remove the copy |
| Information | `Video posters are on: {Version}` | Start, when `Files:Video:FfmpegPath` is set and ffmpeg answered `-version` (the first line of its answer) |
| Debug | `ffmpeg gave no frame of {StorageKey} at the poster offset; trying the first frame` | The retry at offset 0 |
| Warning | `Could not delete the blobs of file {FileId}; its row stays until a later cleanup run` | `FilesCleanup`, rows step |
| Warning | `Could not delete abandoned blob {StorageKey}; a later cleanup run tries again` | `FilesCleanup`, blob sweeps |
| Warning | `The orphan-blob sweep was skipped: files.FileObjects has no rows, so every stored blob would look unowned; a storage root must belong to exactly one database` | `FilesCleanup`, orphan sweep, empty table |
| Warning | `The orphan-blob sweep stopped without deleting further: {Unowned} of {Examined} examined blobs (last under {Prefix}) are named by no row, ...; a storage root must belong to exactly one database` | `FilesCleanup`, orphan sweep, more than half of at least 200 examined keys unowned |
| Warning | `The default development storage root {RootPath} could not be created; uploads and /health/ready will fail until it exists` | Development or Testing only |

The readiness checks are `files` (the `FilesDbContext` database check, as for every schema) and `files-storage` ([above](#storage-root-and-deployment)). The module has no meter of its own; the outbox's `platform.outbox.abandoned{context="Files"}` gauge counts processing that gave up after `Outbox:MaxAttempts`, which leaves the file `Scanning`.

## Testing

- Unit tests, `tests/TemplateName.UnitTests/Files/`: the type policy and the sniffer as tables (polyglots, extension mismatches, SVG, truncated and empty heads, text encodings), the byte cap and checksum (`LimitedHashingStreamTests`), file-name sanitising, the upload handler (quota before and after counting, every failure deleting its blobs), the multipart reader (the file part found by its file name, a second file part ignored, oversized fields, boundaries), the download headers (`Content-Disposition`, the `inline` rule, ranges), the status transitions of `FileObject`, the delete handlers, the list validators, `FilesOptions` validation, the permission source, the startup check and the health check, the local store, and the image processor (sRGB, all eight EXIF orientations, metadata stripped, GIF kept, animated images flattened, WebP thumbnails). The video poster step is tested in `Files/Video/` against a small fake ffmpeg program, `tests/TemplateName.Tests.FakeFfmpeg/` (it can return a frame, sleep, exit non-zero, write too much, write junk, write nothing or flood standard error), which proves the argument order, the cleared environment, the timeout and cancellation kills of the whole process tree, the output cap, the retry at offset 0, the temp copy and its removal, the startup check and the handler's non-fatal rules on any machine. One test runs a real ffmpeg and is skipped unless the environment variable `FFMPEG_PATH` names one.
- Integration tests, `tests/TemplateName.IntegrationTests/Files/` (SQL Server in a container and a temporary root): `UploadTests` (each kind, 413 with no blob left, 415, the quota, the rate limit, a second part ignored), `DownloadTests` (404 for another user, 206 and 416, 304, quarantine blocking the content, `inline`), `ProcessingTests` (EXIF gone, thumbnails, the handler idempotent), `DeleteAndContractsTests` (delete, the integration event, `IFileDirectory`), `FilesCleanupJobTests` (each retention step, orphans and thumbnails, the orphan-sweep brakes), `FilesPersistenceTests` (the schema, the indexes, the seeded permissions), `VideoThumbnailTests` (an MP4 gets a WebP thumbnail with the fake ffmpeg configured, none without it, a failing ffmpeg still leaves the video available, a bad path refuses to start the host). The upgrade-path test applies `UpgradePath/Seeds/Files/InitialFiles.*.sql`.
- The architecture tests apply the layering, boundary, contracts and documentation rules to the module like any other.
<!--#if (notifications && includeSample && files)-->
- The OpenAPI snapshot holds the routes, the upload's `multipart/form-data` body included (ADR 0011).
<!--#endif-->

## Known limits

- **Text must be strict UTF-8.** `csv` and `txt` are checked as UTF-8 with no control characters but tab, LF, form feed and CR, so a CSV saved by Excel in Windows-1252 or a Chinese text in GBK is refused with `files.content_mismatch`. A file whose first 512 bytes end in the middle of a UTF-8 sequence still passes.
- **`mp4` means any ISO-BMFF container.** The check is the `ftyp` box, which HEIC, AVIF, M4A and 3GP files have too; such a file renamed `.mp4` is accepted and served as `video/mp4`.
- **Office files are only proven to be zips.** `docx` and `xlsx` pass on the extension plus the zip signature; a zip of anything named `.docx` is accepted and served as a Word document (as an attachment, never inline).
- **An extension the module does not know is refused at upload, not at start.** Listing `pptx` or `heic` under `Files:Kinds` passes the start-up validation, but every such upload answers 415 `files.type_not_allowed`, because the module cannot check its content. Adding a type means adding it to `FileTypePolicy` with a content check.
- **Extra file parts are ignored**, not refused ([Upload](#upload)).
- **The upload rate limit is fixed** at 30 a minute per user (`files-upload`), with no setting.
- **The quota can be overshot** by up to one file under concurrent uploads, and by image processing ([Quota](#quota)).
- **Browsers cannot stream a private video** through `<video src>` ([Downloads](#downloads)); inline PDFs render from the API's origin without a sandbox.
- **A video's thumbnail needs ffmpeg and is for new uploads only.** It is off until the project installs ffmpeg and sets `Files:Video:FfmpegPath`; videos uploaded earlier are not backfilled; a video's width and height stay null; and ffmpeg is a native parser of untrusted input that cannot be fully contained by the template ([Video thumbnails](#video-thumbnails), including its known limits).
- **An image the library cannot process stays `Scanning`.** If the image library cannot allocate memory for a decode or a resize returns nothing, the processing step throws and the outbox retries until it gives up; the file stays in Scanning and counts toward the quota until retention or a delete.
- **An ambiguous upload commit ends quarantined.** If the database commit succeeds but the response is lost after the blob was deleted, the file is quarantined and reclaimed by retention.
- **The Malay and Chinese error messages** are drafts awaiting a native speaker's review.

## Changelog

Changes to this module are the [`CHANGELOG.md`](../../CHANGELOG.md) entries with scope `files` (release-please prints them as **files:**). To list them from git: `git log --oneline -E --grep='^[a-z]+\(files\)!?:'`.
