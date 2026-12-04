# Files module

## Purpose and boundaries

None.

## Endpoints

| Route | Who | Behaviour |
|---|---|---|
| `POST /api/v1/files` | any signed-in user (no permission), rate limit `files-upload` (30 a minute per user) | `multipart/form-data` with one file part (`Content-Disposition` with `filename*` or `filename`); 201 `{ id, status: "Scanning" }` with `Location: /api/v1/files/{id}` |
| `GET /api/v1/files` | any signed-in user | the caller's own files, newest first: `CursorPage<FileListItemResponse>` (ADR 0010; `pageSize`, `cursor`, `sort` of `createdAt` (default `-createdAt`), `sizeBytes` or `fileName`, `includeTotalCount`) |
| `GET /api/v1/files/{id:guid}` | the owner | `FileResponse`: id, file name, detected content type, kind, status, size, SHA-256, width and height (images), whether there is a thumbnail, created at; clients poll it for the status after an upload |
| `GET /api/v1/files/{id:guid}/content` | the owner | the stored bytes; 409 `files.not_available` while `Scanning` or `Quarantined`; `?inline=true` (see below) |
| `GET /api/v1/files/{id:guid}/thumbnail` | the owner | the image's thumbnail (`image/webp`), always `inline`; 404 `files.not_found` when the file has none, 409 `files.not_available` while `Scanning` or `Quarantined` |
| `DELETE /api/v1/files/{id:guid}` | the owner, or a holder of `files.files.delete` | soft delete; 204 with no body; 404 `files.not_found` for anyone else, for a missing file and for one already deleted (see below) |
| `GET /api/v1/admin/files` | `files.files.view` | every user's files, the same paging and sorts, with the filters `ownerUserId` and `status`; each item adds `ownerUserId` |

The upload is streamed: the body is read with `MultipartReader`, never through `Request.Form` or `IFormFile`, and the file part goes straight to the handler. Text fields before the file part are skipped (each at most 8 KiB, otherwise 400); anything after the first file part is not read, so a second file part is ignored and only the first is stored. Reading on after the stored file to refuse a second one would mean refusing an upload that is already saved. A request that is not `multipart/form-data` with a boundary of at most 128 characters, that has no file part or a file part without a file name, or whose multipart body is cut off answers 400 `files.malformed_upload`; so does an empty file.

The endpoint raises its own request body limit to the largest `Files:Kinds:{Kind}:MaxBytes` plus 1 MiB for the multipart framing, and answers 413 `files.too_large` before reading the body when `Content-Length` is larger than that. The global `Kestrel:Limits:MaxRequestBodySize` (10 MiB) stays for every other endpoint. The per-kind limit is enforced on the bytes received, whatever `Content-Length` says.

The endpoint is not idempotent: the idempotency middleware buffers and hashes the whole body, which would defeat streaming, so `Idempotency-Key` is ignored and a retry stores a second file, which its owner can delete.

The owner routes need only a signed-in user. A file that belongs to someone else, that is deleted or that never existed answers the same 404 `files.not_found` on the metadata, the content and the thumbnail, never 403, so an id's existence is not disclosed. The owner is a condition of every query, not a check after loading, and every read filters `IsDeleted = 0` itself (Dapper, ADR 0006). The storage keys are never returned. `kind` and `status` are the names of `FileKind` (`Image`, `Document`, `Video`) and `FileStatus` (`Scanning`, `Available`, `Quarantined`). Each sort has an index ending in `(Column, Id)`, with and without a leading `OwnerUserId` (`FileObjectConfiguration`).

A delete (`DeleteFileCommandHandler`) is allowed for the file's owner without any permission check, and for another caller only when `IPermissionChecker` says they hold `files.files.delete` (held by `SuperAdmin` only by default). The file is loaded through the repository, which respects the soft-delete filter, so a deleted file is never found again: a second `DELETE` is 404 and cannot raise a second event. A caller who is neither the owner nor a permission holder gets the same 404 `files.not_found` as for an id that never existed, never 403. The handler calls `FileObject.MarkDeleted()` (which raises `FileDeletedDomainEvent`), `IFileObjectRepository.Remove` (the soft-delete interceptor sets `IsDeleted`, `DeletedAt` and `DeletedBy`) and saves once; the row leaves the owner's quota and every read at once. The blobs are not touched: the cleanup job reclaims them after the retention period. The audit trail records a `SoftDeleted` change set for the file.

A download (content or thumbnail) is sent with:

- `Content-Type`: the type the module detected, never the one the client declared; a thumbnail is `image/webp`.
- `X-Content-Type-Options: nosniff`, set by the endpoint itself as well as by the host's security headers.
- `ETag`: the quoted SHA-256 of the stored bytes, which never change; the thumbnail's is the same value followed by `:thumb`. A matching `If-None-Match` answers 304. `Cache-Control: private, no-cache`, so a browser keeps a copy but checks the tag before using it.
- `Accept-Ranges: bytes`. One byte range answers 206 with `Content-Range` (a range ending past the end is cut to the last byte); a range starting past the end answers 416 with `Content-Range: bytes */{length}`. A malformed range, a range in another unit and a request for several ranges get the whole file with 200: ASP.NET Core serves single ranges only, never `multipart/byteranges`.
- `Content-Disposition: attachment` with the stored file name in `filename*` (RFC 5987, UTF-8) and an ASCII `filename` fallback in which anything outside printable ASCII, quotes and backslashes become `_` (RFC 6266), so no name can break the header. `?inline=true` gives `inline` for an image, a video or a document whose detected type is exactly `application/pdf`; any other file stays an attachment, so a browser never renders a text, CSV or Office file as a page of the API's origin.

A row that is `Available` but whose blob is missing from the store is a storage fault: it is logged at error level and answered with 404 `files.not_found`, not 500. The stream is opened per request and disposed by the result whatever it answers (200, 206, 304 or 416).

## Domain model

None.

## Error codes

| Code | HTTP | `params` | Message (en) |
|---|---|---|---|
| `files.too_large` | 413 | — | The file is larger than the size allowed for its type. |
| `files.type_not_allowed` | 415 | — | This type of file is not allowed. |
| `files.content_mismatch` | 415 | — | The content of the file does not match its file name extension. |
| `files.malformed_upload` | 400 | — | The upload must contain exactly one non-empty file. |
| `files.quota_exceeded` | 409 | — | Storing this file would exceed your storage quota. |
| `files.not_available` | 409 | — | The file is not available. |
| `files.not_scanning` | 409 | — | The file is no longer being processed. |
| `files.not_found` | 404 | `id` | File '{id}' was not found. |

The codes are declared in `Domain/Files/FileErrors.cs`. Their messages are in `Resources/FilesErrorMessages.resx` (English) with `FilesErrorMessages.ms.resx` and `FilesErrorMessages.zh-Hans.resx`. `files.not_scanning` is a processing step meeting a file that is no longer `Scanning`; it is not returned to a caller of the upload.

## Events

<!-- Domain events (internal, dispatched through the module outbox) and integration events (published in *.Contracts), with their handlers. -->

| Event | Kind | Raised when | Handlers |
|---|---|---|---|
| `FileUploadedDomainEvent(FileId)` | Domain | An upload is saved (`FileObject.Create`) | `FileUploadedDomainEventHandler`: scans, re-encodes and thumbnails the file (see [Background processing](#background-processing)) |
| `FileDeletedDomainEvent(FileId, OwnerUserId)` | Domain | `FileObject.MarkDeleted`, from the delete endpoint; once per delete, because a deleted file is never loaded again | `FileDeletedDomainEventHandler`: publishes `FileDeletedIntegrationEvent` |
| `FileDeletedIntegrationEvent(Id, OccurredAt, FileId, OwnerUserId)` | Integration (`TemplateName.Modules.Files.Contracts`) | The outbox runs the handler above; `Id` and `OccurredAt` are the outbox message's (ADR 0018), so a retry republishes the same id | Whichever module attached the file; none consumes it yet |

A module that lets its users attach a file stores the file's id and asks `IFileDirectory` (in the same Contracts project) before it accepts it:

```csharp
Task<Result<FileDescriptor>> GetUsableAsync(Guid fileId, Guid requestingUserId, CancellationToken cancellationToken);
// FileDescriptor(Guid Id, string FileName, string ContentType, long SizeBytes)
```

The answer is a descriptor only while the file exists, is not deleted, belongs to `requestingUserId` and is `Available`. Every other case, whether the file is missing, deleted, someone else's, still `Scanning` or `Quarantined`, is the same failure `files.not_found`, so the lookup is no oracle for another user's ids or for a file's processing state. `FileName` is the sanitised stored name, `ContentType` the detected type. `FileDirectory` (`Application/FileDirectory.cs`) reads with Dapper and filters `IsDeleted = 0` itself (ADR 0006). There is no reference counting: deleting a file does not ask who attached it, so a consumer that must not show a deleted file handles `FileDeletedIntegrationEvent` through its own inbox (ADR 0018) and clears its reference.

## Configuration

None.

## Data

None.

## Background processing

`FileUploadedDomainEventHandler` (`Application/Processing/`) runs from the Files outbox after an upload is saved. Delivery is at least once, so it does nothing to a file that is deleted or no longer `Scanning`. It passes the blob to `IFileScanner`; an `Infected` verdict quarantines the file. A document or video then becomes `Available` with its bytes untouched. An image goes to `IImageProcessor` (SkiaSharp, `Infrastructure/Processing/ImageProcessor.cs`, ADR 0044):

- The dimensions are read from the header. An image over `Files:Images:MaxPixels` is quarantined before any pixel is decoded, and so is an image that does not decode.
- JPEG, PNG and WebP are decoded into sRGB, converted from any embedded colour profile, with the EXIF orientation applied. They are then encoded again in their own format (JPEG and WebP at quality 90). This drops EXIF (location, camera), XMP, the original ICC profile, comments and any bytes after the image's end. The JPEG and WebP encoders write a small sRGB profile of their own.
- An animated WebP or APNG is flattened to its first frame; only a GIF keeps its animation. Re-encoding can make a file larger (a palette PNG becomes RGBA, a lossless WebP becomes lossy), so the stored size may exceed the kind's `MaxBytes`, which is checked only at upload.
- A GIF is kept as uploaded, because Skia cannot encode GIF and a change of type would break animation. Only its first frame is decoded, to prove it is an image. Its metadata and any trailing bytes are **not** stripped.
- Every image gets a WebP thumbnail (`IImageProcessor.ThumbnailContentType`, `image/webp`) at most `Files:Images:ThumbnailLongEdge` on its longer side. A smaller image is never scaled up.

The thumbnail is written under a new key. The re-encoded image then replaces the original under the file's own key. The size and SHA-256 of the bytes actually written are saved with `Available`, and so are the dimensions. A quarantined file's blob stays until the retention sweep. Any other failure throws, and the outbox retries.

The default scanner, `PassThroughFileScanner`, reports every file clean. A project plugs a real scanner in by replacing the `IFileScanner` registration after `AddFilesModule`.

### Retention

`FilesCleanupJob` (`Infrastructure/Retention/`) is the recurring job `FilesCleanup` (daily; `Jobs:FilesCleanup:Enabled` and `:Interval` as for every job). Each run takes these steps in order:

1. **Deleted files.** A soft-deleted row whose `DeletedAt` is more than `Files:Retention:Deleted` ago loses its blob and its thumbnail, then the row itself is deleted. Zero skips the step.
2. **Quarantined files.** The same for a quarantined row (not deleted) whose `UpdatedAt`, the moment it was quarantined, else its `CreatedAt`, is more than `Files:Retention:Quarantined` ago. Zero skips the step.
3. **Abandoned uploads.** Blobs under `tmp/` last written more than a day ago go (an upload moves its blob out within seconds).
4. **Partial writes.** Files in the root's `.partial` folder older than a day go (`IFileStorage.PurgePartialsAsync`); nothing else in the root is touched.
5. **Orphan blobs.** A crash or a failed cleanup between an upload's move and its save leaves a final blob with no row. The job lists the blobs of the current month and the two before it (`yyyy/MM`, UTC) that are more than a day old, looks each batch of at most 200 keys up, and deletes only a blob that no row, deleted or not, names as its `StorageKey` or its `ThumbnailStorageKey`. An orphan in an older month is never reclaimed; remove it by hand if it matters.

The row steps read `Retention:BatchSize` rows a batch in key order and run at most `Jobs:MaxBatchesPerRun` batches each, so a backlog drains over several runs. Blobs go before their row: a blob delete that fails (other than a blob already gone) is logged and keeps the row for the next run, and the step goes on with the next row. The orphan sweep reads the whole window every run, because a capped listing would keep reaching the same owned blobs first. Its run time therefore grows with the number of blobs in the three-month window. Each row step starts again at the lowest key every run, so rows whose blob deletes keep failing (each failure is logged) can hold back the rows after them once they fill whole batches. A purged row leaves no audit trail of its own (the delete bypasses the change tracker); its soft delete was recorded when it happened.

The readiness check `files-storage` (`Infrastructure/Storage/FilesStorageHealthCheck.cs`, tag `ready`) fails while the storage root does not exist or a probe file cannot be created and deleted in it. It never creates the root; on start, Development and Testing create the built-in temp-folder default when `Files:Local:RootPath` is unset, and never a configured root.

## Observability

None.

## Testing

None.

## Changelog

None.
