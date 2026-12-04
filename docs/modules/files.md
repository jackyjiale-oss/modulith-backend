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
| `GET /api/v1/admin/files` | `files.files.view` | every user's files, the same paging and sorts, with the filters `ownerUserId` and `status`; each item adds `ownerUserId` |

The upload is streamed: the body is read with `MultipartReader`, never through `Request.Form` or `IFormFile`, and the file part goes straight to the handler. Text fields before the file part are skipped (each at most 8 KiB, otherwise 400); anything after the first file part is not read, so a second file part is ignored and only the first is stored. Reading on after the stored file to refuse a second one would mean refusing an upload that is already saved. A request that is not `multipart/form-data` with a boundary of at most 128 characters, that has no file part or a file part without a file name, or whose multipart body is cut off answers 400 `files.malformed_upload`; so does an empty file.

The endpoint raises its own request body limit to the largest `Files:Kinds:{Kind}:MaxBytes` plus 1 MiB for the multipart framing, and answers 413 `files.too_large` before reading the body when `Content-Length` is larger than that. The global `Kestrel:Limits:MaxRequestBodySize` (10 MiB) stays for every other endpoint. The per-kind limit is enforced on the bytes received, whatever `Content-Length` says.

The endpoint is not idempotent: the idempotency middleware buffers and hashes the whole body, which would defeat streaming, so `Idempotency-Key` is ignored and a retry stores a second file, which its owner can delete.

The owner routes need only a signed-in user. A file that belongs to someone else, that is deleted or that never existed answers the same 404 `files.not_found` on the metadata, the content and the thumbnail, never 403, so an id's existence is not disclosed. The owner is a condition of every query, not a check after loading, and every read filters `IsDeleted = 0` itself (Dapper, ADR 0006). The storage keys are never returned. `kind` and `status` are the names of `FileKind` (`Image`, `Document`, `Video`) and `FileStatus` (`Scanning`, `Available`, `Quarantined`). Each sort has an index ending in `(Column, Id)`, with and without a leading `OwnerUserId` (`FileObjectConfiguration`).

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

None.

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

## Observability

None.

## Testing

None.

## Changelog

None.
