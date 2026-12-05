# Media Uploads (Files Module) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add an optional `Files` module (switch `files`, default on) that accepts streamed uploads of PDFs, documents, images and video, validates them by content, processes images, and serves them back privately with Range support.

**Architecture:** One module `TemplateName.Modules.Files` plus `.Files.Contracts`, schema `files`, scaffolded with `dotnet new modulith-module`. Storage is an internal `IFileStorage` with a Local provider. The upload endpoint streams multipart to a temporary blob, inserts the row as `Scanning` with an outbox event, and an outbox handler scans, re-encodes images and makes the thumbnail. Other modules attach files through `IFileDirectory` in Contracts.

**Tech Stack:** ASP.NET Core 10, EF Core (writes) and Dapper (reads), SQL Server, the module's own outbox, recurring jobs, one image library chosen in Task 1.

**Spec:** `docs/superpowers/specs/2026-12-04-media-uploads-design.md`

**Setup:** Work in a short-path worktree (for example `C:\w\fs`, branch `feat/files-module`); the path guard refuses deep paths. Run all commands from its root.

## Global Constraints

- `TemplateName` is the placeholder; never hard-code a project name.
- Tests are written first and are green; warnings are errors in Release (`dotnet build -c Release`).
- No `DateTime.Now`/`UtcNow`; inject `TimeProvider`. UTC `DateTime` properties are named `{Event}At`.
- Every new error code exists in `en`, `ms` and `zh-Hans` `.resx`. Never edit an applied migration; add a new one.
- No new package outside `Directory.Packages.props` (Central Package Management) and the licence allow-list in `build/licenses/`; read its terms for usage fees.
- Switch markers (`//#if (files)`, `<!--#if (files)-->`) are on-only regions in the all-on tree, never an `#else`, each on its own line, and never inside a `///` doc comment. Copy the marker form an existing `notifications` marker uses in the same file type.
- A module reads no other module's tables; cross-module only through `.Contracts`.
- Commit headers are Conventional Commits, at most 72 characters; never `--no-verify`. Stage new files (`git add`) before `bash build/scripts/project-index.sh`.
- Default allowlist: jpg, png, webp, gif; pdf, docx, xlsx, csv, txt; mp4, webm. SVG and HTML are never allowed. The upload endpoint is never marked idempotent. The global `Kestrel:Limits:MaxRequestBodySize` (10 MiB) stays unchanged.
- Error codes and statuses: `files.too_large` 413, `files.type_not_allowed` 415, `files.content_mismatch` 415, `files.malformed_upload` 400, `files.quota_exceeded` 409, `files.not_available` 409, `files.not_found` 404.

## Review Focus

Inputs the spec implies but its tests would not hit, most likely first. Each has its test in the named task.

1. A zero-byte file: rejected as `files.malformed_upload`, no blob, no row (Task 10).
2. A hostile file name (path separators, `..`, Windows reserved names like `CON`, trailing dots, bidi override characters, 1,000 characters): stored only as a sanitised display name, never in a path (Tasks 9 and 10).
3. The client aborting mid-upload: no temporary blob remains (Task 10).
4. A multipart body with no file part, two file parts, or a text field before the file: 400 `files.malformed_upload`, nothing stored (Task 11).
5. A malformed, multi-range or past-the-end `Range` header: 416 or the full body, never a 500 (Task 13).

## File Structure

`src/Modules/Files/TemplateName.Modules.Files/`: `Domain/Files/` (aggregate, enums, errors, `Events/`), `Application/` (`Abstractions/`, `Files/{Upload,Get,List,Content,Delete}/`, `Processing/`, `FilesPermissions.cs`, `FilesPermissionSource.cs`), `Infrastructure/` (`Persistence/`, `Storage/`, `Inspection/`, `Retention/`), `Endpoints/`, `Resources/`, `FilesModule.cs`. `src/Modules/Files/TemplateName.Modules.Files.Contracts/`: `IFileDirectory`, `FileDescriptor`, `FileDeletedIntegrationEvent`. Tests mirror under `tests/TemplateName.{UnitTests,IntegrationTests}/Files/`.

---

### Task 1: Settle the open facts

**Files:** Create `docs/adr/0044-file-storage-module.md` (status Proposed); Modify `Directory.Packages.props`, `build/licenses/*` if the tool needs an entry.

**Produces:** the chosen image library (name, version, licence) in `Directory.Packages.props`; a recorded answer for each open risk in the spec.

- [ ] **Step 1:** Read the current licence terms of SkiaSharp and Magick.NET (and ImageSharp, to confirm or drop the recalled usage fee). Pick one; write the reasoning, with the terms' source, into the ADR's Decision section.
- [ ] **Step 2:** Add the package with an exact version to `Directory.Packages.props` (a native-assets package too if the choice needs one for Linux without system libraries). Run the command the `licenses` job in `.github/workflows/ci.yml` runs; expected: pass.
- [ ] **Step 3:** In a scratch console project outside the repo, decode a JPEG with EXIF, re-encode it and write a thumbnail; publish for `linux-x64`; run it in `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra` as the non-root user with `docker run`. Expected: it runs and the output has no EXIF. If it fails, pick the next candidate and repeat.
- [ ] **Step 4:** Read `docs/adr/0043-version-1-0-and-what-the-package-promises.md` in full; record whether adding a template parameter with a default is compatible. In `docs/deployment/iis.md` and the IIS deploy script (find its exact name with Glob under `build/scripts`), find how `web.config` and request limits are handled; record whether `maxAllowedContentLength` must be shipped or documented.
- [ ] **Step 5:** Commit `docs(files): record the storage ADR and the image library`.

### Task 2: Map 413 and 415 errors

**Files:** Modify `src/BuildingBlocks/TemplateName.SharedKernel/ErrorType.cs` and `Error.cs`, `src/BuildingBlocks/TemplateName.Web.Common/Results/ResultExtensions.cs` (status switch near line 43), the building-block docs page that lists error types; Test: the existing `ToProblem` status-mapping test (Grep `ToProblem` under `tests/TemplateName.UnitTests`).

**Produces:** `ErrorType.PayloadTooLarge`, `ErrorType.UnsupportedMediaType`; `Error.PayloadTooLarge(string code, string message)`, `Error.UnsupportedMediaType(string code, string message)`; `ToProblem()` answers 413 and 415. Docs describe the types generically and name no module.

- [ ] **Step 1:** Add test cases `PayloadTooLarge_maps_to_413` and `UnsupportedMediaType_maps_to_415` asserting the ProblemDetails status and `code`.
- [ ] **Step 2:** Run the unit tests for that class; expected: the two new cases FAIL.
- [ ] **Step 3:** Add the enum members, the two factories and the two mapping arms.
- [ ] **Step 4:** Re-run; expected: PASS. Run `dotnet test tests/TemplateName.ArchitectureTests`; expected: PASS.
- [ ] **Step 5:** Commit `feat(<scope per CONTRIBUTING.md>): add 413 and 415 error types`.

### Task 3: Scaffold the module and wire the switch

**Files:** the generated `src/Modules/Files/**`; Modify the shared files the scaffold edits (`src/Host/TemplateName.Api/Program.cs`, the Api, UnitTests, ArchitectureTests and IntegrationTests `.csproj` files, `TemplateName.slnx`, `build/docker/Dockerfile`, `tests/TemplateName.ArchitectureTests/Assemblies.cs`, `CONTRIBUTING.md`); Modify `.template.config/template.json`.

**Produces:** a building all-on tree with the `files` switch defined.

- [ ] **Step 1:** At the solution root run `dotnet new modulith-module -n Files --prefix TemplateName --contracts true --allow-scripts yes` (the module template must be installed from this checkout). Then `git add -A src/Modules/Files` and every changed shared file. Expected: it builds, the first migration exists; any `add by hand:` lines it prints are applied by hand.
- [ ] **Step 2:** Wrap each shared-file line the scaffold added (and the `Files` project lines in the module's own consumers) in the file type's `files` marker, one marker pair per contiguous region.
- [ ] **Step 3:** In `template.json` add the `files` bool symbol (default `true`, description "Include the Files module (streamed uploads of documents, images and video).") and a `(!files)` modifier excluding `src/Modules/Files/**`, `tests/TemplateName.UnitTests/Files/**`, `tests/TemplateName.IntegrationTests/Files/**`, `tests/TemplateName.IntegrationTests/UpgradePath/Seeds/Files/**`, `docs/modules/files.md`, `docs/adr/0044-file-storage-module.md`. Append `|| !files` to the lock-file condition and to the OpenAPI-snapshot condition.
- [ ] **Step 4:** `dotnet build -c Release` and `dotnet test tests/TemplateName.ArchitectureTests`; expected: PASS (the architecture tests pick the module up through `Assemblies.cs`).
- [ ] **Step 5:** Commit `feat(files): scaffold the Files module behind a switch`.

### Task 4: Smoke, matrix and dead-reference plumbing

**Files:** Modify `build/scripts/template-smoke.sh` (usage, arg parsing near line 80, generate call near line 222, the dead-reference call near line 538), `build/scripts/dead-reference-check.sh`, `.github/workflows/template-matrix.yml`, `build/scripts/check-commit-msg.sh`, `docs/adr/0035-template-switches-by-engine-conditionals.md`; Test: `build/scripts/tests/template-smoke-args.test.sh`, `build/scripts/tests/dead-reference-check.test.sh`.

**Produces:** `template-smoke.sh --files true|false` (default true); `dead-reference-check.sh <dir> <notifications> <includeSample> <caching> <files>`; matrix legs `no-files` and `--files false` added to the existing all-off legs.

- [ ] **Step 1:** Add test cases: the arg test accepts `--files false`, rejects `--files maybe`; the dead-reference test generates a fixture mentioning the Files module in a docs page without a marker and expects the check to flag it when `files=false`.
- [ ] **Step 2:** Run both test scripts; expected: the new cases FAIL.
- [ ] **Step 3:** Implement the option, the fifth argument and its patterns (`Modules.Files`, `files.`, `/api/v1/files`, `docs/modules/files.md`), the matrix legs and the `files` commit scope; append an ADR 0035 paragraph naming the fourth switch.
- [ ] **Step 4:** Re-run both tests; expected: PASS. Run `bash build/scripts/template-smoke.sh --generate-only` and again with `--files false`; expected: both generate and build.
- [ ] **Step 5:** Commit `ci(files): add the files switch to smoke, matrix and checks`.

### Task 5: Domain, events, errors

**Files:** Create under `Domain/Files/`: `FileObject.cs`, `FileKind.cs`, `FileStatus.cs`, `FileErrors.cs`, `Events/FileUploadedDomainEvent.cs`, `Events/FileDeletedDomainEvent.cs`; `Resources/FilesErrorMessages.resx`, `.ms.resx`, `.zh-Hans.resx`, `FilesErrorMessages.cs`; Test: `tests/TemplateName.UnitTests/Files/Domain/FileObjectTests.cs`.

**Produces:**
- `enum FileKind { Image, Document, Video }`; `enum FileStatus { Scanning, Available, Quarantined }` (deletion is the soft-delete flag, not a fourth status).
- `internal sealed class FileObject : AggregateRoot<Guid>, IAuditable, ISoftDeletable`, `[Audited]`, with `static Result<FileObject> Create(Guid ownerUserId, string storageKey, string originalFileName, string? declaredContentType, string detectedContentType, FileKind kind, long sizeBytes, string checksumSha256, DateTimeOffset now)` (status `Scanning`, raises `FileUploadedDomainEvent(Guid FileId)`), `Result MarkAvailable(long sizeBytes, string checksumSha256, int? width, int? height, string? thumbnailStorageKey)`, `Result Quarantine()`, `Result MarkDeleted()` (raises `FileDeletedDomainEvent(Guid FileId, Guid OwnerUserId)`). `MarkAvailable` and `Quarantine` fail with `FileErrors.NotScanning` unless the status is `Scanning`.
- `static class FileErrors` with `TooLarge`, `TypeNotAllowed`, `ContentMismatch`, `MalformedUpload`, `QuotaExceeded`, `NotAvailable`, `NotScanning` (Conflict, `files.not_scanning`) and `NotFound(Guid id)`, one per code in Global Constraints (`TooLarge` uses `Error.PayloadTooLarge`, the two 415 ones `Error.UnsupportedMediaType`, from Task 2); all eight codes in the three `.resx` files.

- [ ] **Step 1:** Write `FileObjectTests`: `Create_starts_scanning_and_raises_uploaded`, `MarkAvailable_requires_scanning`, `Quarantine_requires_scanning`, `MarkDeleted_raises_deleted_event`, `Create_rejects_a_negative_size`.
- [ ] **Step 2:** Run `dotnet test --filter FileObjectTests`; expected: FAIL (types missing).
- [ ] **Step 3:** Implement the types as above; `Id = SequentialGuid.Create(now)`; `StorageKey` carries `[AuditIgnore]`, as does any column with a database default.
- [ ] **Step 4:** Run the filter and the existing localization test that checks every code has all three languages; expected: PASS.
- [ ] **Step 5:** Commit `feat(files): add the file aggregate and its errors`.

### Task 6: Persistence and migration

**Files:** Create `Infrastructure/Persistence/{FilesDbContext,FileObjectConfiguration,FileObjectRepository}.cs`, `Application/Abstractions/{IFileObjectRepository,IUnitOfWork}.cs`, `Infrastructure/Persistence/Migrations/*InitialFiles*`, `tests/TemplateName.IntegrationTests/UpgradePath/Seeds/Files/InitialFiles.seed.sql` and `.verify.sql`; Modify the scaffolded `FilesModule.cs`; Test: `tests/TemplateName.IntegrationTests/Files/FilesPersistenceTests.cs`.

**Produces:** `FilesDbContext.Schema = "files"`; `IFileObjectRepository { Task<FileObject?> GetByIdAsync(Guid id, CancellationToken ct); void Add(FileObject file); void Remove(FileObject file); }`; unique index on `StorageKey`; indexes on `(OwnerUserId, CreatedAt, Id)` and `(Status)`; `Key` is `ValueGeneratedNever()`.

- [ ] **Step 1:** Write `FilesPersistenceTests`: `Round_trips_a_file_object`, `Storage_key_is_unique`, `Remove_soft_deletes_and_hides_the_row`, `Saving_a_file_writes_an_audit_change_set` (uses the existing audit end-to-end helper).
- [ ] **Step 2:** Run the class (Docker needed); expected: FAIL.
- [ ] **Step 3:** Implement the context, configuration and repository; adjust the scaffolded migration or regenerate with `dotnet ef migrations add InitialFiles --project src/Modules/Files/TemplateName.Modules.Files --startup-project src/Host/TemplateName.Api --context FilesDbContext --output-dir Infrastructure/Persistence/Migrations`; write the seed and verify scripts like `Seeds/Sample/InitialSample.*`.
- [ ] **Step 4:** Run the class, `UpgradePathTests` and `UpgradeLadderGuardTests`; expected: PASS.
- [ ] **Step 5:** Commit `feat(files): persist file objects in the files schema`.

### Task 7: Options and the storage-root check

**Files:** Create `Infrastructure/FilesOptions.cs`, `Infrastructure/Storage/FilesStorageStartupCheck.cs`; Modify `FilesModule.cs`, `src/Host/TemplateName.Api/appsettings.json` (inside the `files` marker); Test: `tests/TemplateName.UnitTests/Files/FilesOptionsTests.cs`, `FilesStorageStartupCheckTests.cs` (model on `tests/TemplateName.UnitTests/Auth/DataProtection/KeyRingStartupCheckTests.cs`).

**Produces:** `FilesOptions` bound from `Files` with `Local.RootPath`, `Kinds` (a dictionary keyed by `FileKind` with `Extensions` and `MaxBytes`), `Images.MaxPixels`, `Images.ThumbnailLongEdge`, `MaxBytesPerUser`, `Retention.Deleted`, `Retention.Quarantined`, validated on start. Defaults match the spec's allowlist. `FilesStorageStartupCheck.Validate(FilesOptions, string contentRootPath, bool isDevelopmentOrTesting)` returns a failure message or null.

- [ ] **Step 1:** Write tests: negative or zero limits refused; the default allowlist exactly matches Global Constraints and contains no `svg` or `html`; outside Development and Testing a missing, relative, content-root-nested or unwritable root fails; in Development and Testing an unset root resolves to a folder under the system temp path.
- [ ] **Step 2:** Run the filters; expected: FAIL.
- [ ] **Step 3:** Implement; the check does a write probe (create and delete a file); register `ValidateOnStart` and the check like the key-ring one.
- [ ] **Step 4:** Run; expected: PASS.
- [ ] **Step 5:** Commit `feat(files): add options and the storage root check`.

### Task 8: Content inspection

**Files:** Create `Infrastructure/Inspection/{FileTypeSniffer,FileTypePolicy}.cs`; Test: `tests/TemplateName.UnitTests/Files/Inspection/FileTypeSnifferTests.cs`, `FileTypePolicyTests.cs`.

**Produces:** `static SniffResult FileTypeSniffer.Detect(ReadOnlySpan<byte> head)` with `record SniffResult(bool Recognised, string ContentType, string Family)` (`Family` is `jpeg`, `png`, `webp`, `gif`, `pdf`, `zip`, `mp4`, `webm`, `text`); `Result<AcceptedFile> FileTypePolicy.Evaluate(FilesOptions options, string fileName, ReadOnlySpan<byte> head)` with `record AcceptedFile(FileKind Kind, string ContentType, string Extension)`; fails with `FileErrors.TypeNotAllowed` (extension not allowlisted, SVG, HTML) or `FileErrors.ContentMismatch` (extension and sniffed family disagree; zip-based extensions need the `zip` family; `csv` and `txt` need printable text with no NUL in the head).

- [ ] **Step 1:** Write table-driven tests: each allowed type with a real magic header passes; `.pdf` holding PNG bytes is `ContentMismatch`; `.svg` and `.html` are `TypeNotAllowed` whatever the bytes; `.jpg` with an HTML payload is `ContentMismatch`; a `.png` followed by a script is accepted by the sniff (the re-encode removes it, Task 12); a truncated 3-byte head and an empty head fail.
- [ ] **Step 2:** Run; expected: FAIL.
- [ ] **Step 3:** Implement by signature (JPEG `FF D8 FF`, PNG, GIF87a/89a, RIFF…WEBP, `%PDF-`, `PK`, `ftyp` at offset 4, EBML `1A 45 DF A3`).
- [ ] **Step 4:** Run; expected: PASS.
- [ ] **Step 5:** Commit `feat(files): detect file types by content`.

### Task 9: File storage

**Files:** Create `Application/Abstractions/IFileStorage.cs`, `Infrastructure/Storage/LocalFileStorage.cs`; Test: `tests/TemplateName.UnitTests/Files/Storage/LocalFileStorageTests.cs`.

**Produces:** `IFileStorage { Task WriteAsync(string key, Stream content, CancellationToken ct); Task<Stream> OpenReadAsync(string key, CancellationToken ct); Task MoveAsync(string fromKey, string toKey, CancellationToken ct); Task DeleteAsync(string key, CancellationToken ct); IAsyncEnumerable<string> ListOlderThanAsync(string prefix, DateTimeOffset cutoff, CancellationToken ct); }` and `LocalFileStorage(IOptions<FilesOptions>)`. Keys are `tmp/{guid}` and `{yyyy}/{MM}/{guid}`; any key containing `..`, a rooted path, a drive letter or a separator beyond the prefix form throws `ArgumentException`.

- [ ] **Step 1:** Write tests: write then read returns the bytes; `Move` is atomic and removes the source; `Delete` of a missing key is a no-op; keys `../x`, `/etc/x`, `C:\x`, `tmp/../../x` all throw; `ListOlderThan` returns only older keys; a hostile name such as `CON` never reaches a path because keys are generated (assert keys are GUID-based).
- [ ] **Step 2:** Run; expected: FAIL.
- [ ] **Step 3:** Implement with `FileStream` (`FileOptions.Asynchronous`), writing to the final path through a same-volume temp then `File.Move`; resolve every key with `Path.GetFullPath` and verify it stays under the root.
- [ ] **Step 4:** Run; expected: PASS.
- [ ] **Step 5:** Commit `feat(files): add the local file storage`.

### Task 10: Upload handler

**Files:** Create `Application/Files/Upload/{UploadFileCommand,UploadFileResponse,UploadFileCommandHandler,UploadFileCommandValidator}.cs`, `Application/Files/Upload/LimitedHashingStream.cs`, `Application/FileNames.cs`; Modify `FilesModule.cs`; Test: `tests/TemplateName.UnitTests/Files/Upload/UploadFileCommandHandlerTests.cs`, `FileNamesTests.cs`, `LimitedHashingStreamTests.cs`.

**Consumes:** `IFileStorage`, `FileTypePolicy`, `IFileObjectRepository`, `IUnitOfWork`, `ICurrentUser`, `TimeProvider`, `FilesOptions`.
**Produces:** `record UploadFileCommand(Stream Content, string FileName, string? DeclaredContentType)`; `record UploadFileResponse(Guid Id, string Status)`; handler `ICommandHandler<UploadFileCommand, UploadFileResponse>`; `static string FileNames.Sanitise(string fileName)` (display name only: strips directory parts, control, bidi and reserved characters, trims trailing dots and spaces, caps at 255 characters, falls back to `file`); `LimitedHashingStream(Stream inner, long maxBytes)` that throws a typed `UploadTooLargeException` past the cap and exposes `long BytesRead` and `string ChecksumHex()`.

Handler order: read the first bytes into a head buffer, run `FileTypePolicy.Evaluate`, check the per-user quota (sum of non-deleted `SizeBytes` plus this file's cap), write to `tmp/{guid}` through the counting stream, `Move` to the final key, `Add` the `FileObject`, save. Any failure or cancellation deletes the temporary and final blobs.

- [ ] **Step 1:** Write handler tests with a fake storage: `Happy_path_stores_one_blob_and_one_row_scanning`; `Oversize_returns_too_large_and_leaves_no_blob`; `Zero_bytes_returns_malformed_upload_and_leaves_nothing`; `Mismatched_type_returns_content_mismatch_before_writing`; `Quota_exceeded_returns_409`; `Save_failure_deletes_the_blob`; `Cancellation_deletes_the_temporary_blob`. `FileNamesTests`: the hostile names from Review Focus 2 each yield a safe display name. `LimitedHashingStreamTests`: the cap counts received bytes, the checksum matches SHA-256 of the input.
- [ ] **Step 2:** Run `--filter Files.Upload`; expected: FAIL.
- [ ] **Step 3:** Implement as above; the validator rejects an empty `FileName`.
- [ ] **Step 4:** Run; expected: PASS.
- [ ] **Step 5:** Commit `feat(files): upload files through a streaming handler`.

### Task 11: Upload endpoint

**Files:** Create `Endpoints/FileEndpoints.cs`, `Endpoints/MultipartUpload.cs`; Modify `src/BuildingBlocks/TemplateName.Web.Common/Security/RateLimitPolicies.cs` and `HttpSecurityExtensions.cs` (policy `FilesUpload`, per user, same pattern as the existing policies), `FilesModule.cs`, `tests/TemplateName.IntegrationTests/Infrastructure/IntegrationTestWebAppFactory.cs` (inside a `files` marker: `Files:Local:RootPath` set to a per-run temp directory); Test: `tests/TemplateName.IntegrationTests/Files/UploadTests.cs`.

**Produces:** `POST /api/v1/files` (group tag "Files", 401 for anonymous, `Produces<UploadFileResponse>(201)`, `Accepts` multipart declared for OpenAPI, `RequireRateLimiting(FilesUpload)`, no `WithIdempotency()`); `MultipartUpload.ReadSingleFileAsync(HttpRequest, CancellationToken)` returning the file part's stream, name and content type or a `files.malformed_upload` failure; the endpoint sets `IHttpMaxRequestBodySizeFeature.MaxRequestBodySize` to the largest `FilesOptions.Kinds` cap and never touches `Request.Form`.

- [ ] **Step 1:** Write `UploadTests`: `Uploads_each_allowed_kind` (small real jpg, pdf, mp4 header+bytes), `Oversize_returns_413_and_no_blob_on_disk`, `Mismatch_returns_415`, `Quota_returns_409`, `Anonymous_returns_401`, `No_file_part_returns_400`, `Two_file_parts_returns_400`, `Text_field_before_the_file_still_uploads_or_400_consistently_and_stores_nothing_on_400`, `Zero_byte_file_returns_400`, `Upload_endpoint_is_not_idempotent` (assert no `IdempotentEndpointMetadata`), `Global_body_limit_is_unchanged` (the existing host test keeps 10485760).
- [ ] **Step 2:** Run the class; expected: FAIL.
- [ ] **Step 3:** Implement the endpoint and policy.
- [ ] **Step 4:** Run the class and `HostTests`; expected: PASS. The OpenAPI snapshot test fails; regenerate it in Task 16, not here.
- [ ] **Step 5:** Commit `feat(files): add the streaming upload endpoint`.

### Task 12: Scan and image processing

**Files:** Create `Application/Processing/{IFileScanner,PassThroughFileScanner,IImageProcessor,FileUploadedDomainEventHandler}.cs`, `Infrastructure/Processing/ImageProcessor.cs`; Modify `FilesModule.cs`; Test: `tests/TemplateName.UnitTests/Files/Processing/*`, `tests/TemplateName.IntegrationTests/Files/ProcessingTests.cs`.

**Produces:** `IFileScanner { Task<ScanVerdict> ScanAsync(Stream content, CancellationToken ct); }` with `enum ScanVerdict { Clean, Infected }`; `IImageProcessor { Task<ImageResult?> ReencodeAsync(Stream source, CancellationToken ct); }` returning null when the pixel cap `FilesOptions.Images.MaxPixels` (read from the header before decoding) is exceeded, else `record ImageResult(Stream Reencoded, Stream Thumbnail, int Width, int Height)`; `FileUploadedDomainEventHandler : IDomainEventHandler<FileUploadedDomainEvent>` that returns without effect unless the status is `Scanning`, then scans, processes images, writes the final bytes (and thumbnail) and calls `MarkAvailable` or `Quarantine`.

- [ ] **Step 1:** Write tests: `Infected_file_is_quarantined`; `Over_pixel_cap_image_is_quarantined_without_decoding`; `Image_is_reencoded_without_exif_and_gets_a_thumbnail` (a fixture JPEG with GPS EXIF; assert no EXIF in the stored bytes); `Final_size_and_checksum_describe_the_stored_bytes`; `Handler_is_idempotent_when_the_status_is_not_scanning`; `Document_and_video_become_available_untouched`.
- [ ] **Step 2:** Run; expected: FAIL.
- [ ] **Step 3:** Implement with the library from Task 1; the pass-through scanner always returns `Clean`.
- [ ] **Step 4:** Run; expected: PASS.
- [ ] **Step 5:** Commit `feat(files): scan files and re-encode images after upload`.

### Task 13: Read side and downloads

**Files:** Create `Application/Files/{Get,List,Content}/*` queries, handlers and responses; `Application/FilesPermissions.cs`, `Application/FilesPermissionSource.cs`; Modify `Endpoints/FileEndpoints.cs`, `FilesModule.cs`; Test: `tests/TemplateName.IntegrationTests/Files/DownloadTests.cs`.

**Produces:** `GET /api/v1/files` (own files, `CursorPage`, ADR 0010), `GET /api/v1/files/{id}`, `GET /api/v1/files/{id}/content`, `GET /api/v1/files/{id}/thumbnail`, `GET /api/v1/admin/files` (`files.files.view`). Constants `FilesPermissions.View = "files.files.view"` and `FilesPermissions.Delete = "files.files.delete"`; the permission source registers both under module `files`. Content returns `Results.File(stream, detectedContentType, enableRangeProcessing: true, entityTag: checksum)`, `X-Content-Type-Options: nosniff`, `attachment` unless `?inline=true` on an image, pdf or video.

- [ ] **Step 1:** Write `DownloadTests`: `Owner_downloads_the_exact_bytes`; `Another_user_gets_404_for_metadata_content_and_thumbnail`; `Range_request_returns_206_with_the_slice`; `Invalid_multi_and_past_end_ranges_never_500` (416 or the full body); `Scanning_and_quarantined_content_returns_409_not_available`; `Content_type_is_the_detected_type_and_has_nosniff`; `Inline_only_for_image_pdf_video`; `Hostile_stored_name_is_encoded_in_content_disposition`; `List_pages_by_cursor`; `Admin_list_needs_the_view_permission`.
- [ ] **Step 2:** Run; expected: FAIL.
- [ ] **Step 3:** Implement the Dapper reads (filter `IsDeleted = 0` in the query) and the endpoints; a not-owned id returns the same `files.not_found` as a missing one.
- [ ] **Step 4:** Run; expected: PASS.
- [ ] **Step 5:** Commit `feat(files): read and download files`.

### Task 14: Delete and the contracts

**Files:** Create `Application/Files/Delete/*`, `Application/FileDirectory.cs`, `Application/Files/FileDeletedDomainEventHandler.cs`; in the Contracts project `IFileDirectory.cs`, `FileDescriptor.cs`, `FileDeletedIntegrationEvent.cs`; Modify `Endpoints/FileEndpoints.cs`, `FilesModule.cs`; Test: `tests/TemplateName.IntegrationTests/Files/DeleteAndContractsTests.cs`, the architecture `ContractsTests` (existing).

**Produces:** `DELETE /api/v1/files/{id}` (owner or `files.files.delete`; 204; 404 for others); `IFileDirectory { Task<Result<FileDescriptor>> GetUsableAsync(Guid fileId, Guid requestingUserId, CancellationToken ct); }`; `sealed record FileDescriptor(Guid Id, string FileName, string ContentType, long SizeBytes)`; `sealed record FileDeletedIntegrationEvent(Guid Id, Guid FileId, Guid OwnerUserId)` where `Id` is the outbox message id; the domain-event handler publishes it through `IIntegrationEventPublisher`.

- [ ] **Step 1:** Write tests: `Owner_deletes_and_the_file_disappears`; `Admin_with_permission_deletes_another_users_file`; `Delete_raises_the_integration_event_once`; `GetUsable_returns_the_file_only_when_available_and_owned`; `GetUsable_hides_scanning_quarantined_deleted_and_foreign_files`; the contracts project references only SharedKernel (architecture test).
- [ ] **Step 2:** Run; expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Run these and the architecture tests; expected: PASS.
- [ ] **Step 5:** Commit `feat(files): delete files and expose IFileDirectory`.

### Task 15: Retention job and health check

**Files:** Create `Infrastructure/Retention/FilesCleanupJob.cs`, `Infrastructure/Storage/FilesStorageHealthCheck.cs`; Modify `FilesModule.cs`; Test: `tests/TemplateName.IntegrationTests/Files/FilesCleanupJobTests.cs`.

**Produces:** `FilesCleanupJob : IRecurringJob` (daily) deleting soft-deleted and quarantined rows older than `Files:Retention:*`, blobs first, in the bounded batches ADR 0028 describes (copy the batch settings use from `AuditTrailsCleanupJob`), and removing `tmp/` blobs older than one day; a `ready` health check named for the schema that probes the root. Registered with `AddRecurringJob<FilesCleanupJob>()`.

- [ ] **Step 1:** Write tests: a deleted file past retention loses its blob (and thumbnail) then its row; one inside retention is untouched; an old `tmp/` blob is removed and a fresh one kept; a failing blob delete keeps the row for the next run; the health check fails for an unwritable root.
- [ ] **Step 2:** Run; expected: FAIL.
- [ ] **Step 3:** Implement. Use the 5-minute command timeout the Notifications cleanup tests needed if a test seeds many rows.
- [ ] **Step 4:** Run, plus `CleanupSchemaTests`; expected: PASS.
- [ ] **Step 5:** Commit `feat(files): clean up deleted files and abandoned uploads`.

### Task 16: Deployment, docs, ADR, snapshot, index

**Files:** Modify `docker-compose.yml` (a volume for the API mounted at the configured root, inside a `files` marker), `docs/deployment/iis.md`, `docs/deployment/docker.md`, `docs/deployment/production-checklist.md`, `docs/services/api.md` (the `Files:*` config keys), `docs/architecture/overview.md` (module map, data ownership row, decisions row, all in `files` markers using that file's marker forms), `docs/blueprint-review.md` (move file storage out of the backlog; update the scope cutoff), `docs/README.md`, `docs/adr/0044-file-storage-module.md` (set Accepted); Create `docs/modules/files.md` (from `docs/modules/_template.md`; include the attach recipe, the soft quota race, the shallow zip check, the browser `<video>` limitation, and the IIS/proxy limit notes from Task 1); Modify the OpenAPI snapshot `tests/TemplateName.IntegrationTests/Documentation/OpenApiSnapshotTests.OpenApi_document_matches_snapshot.verified.json`; the generated project index.

- [ ] **Step 1:** Run `OpenApiSnapshotTests`; expected: FAIL on the new routes. Accept the new snapshot with the repo's usual process (see `docs/adr/0011-in-repo-openapi-snapshot.md`); the compatibility gate must pass as additive.
- [ ] **Step 2:** Write the docs and ADR changes above; every sentence naming the Files module in a shared page sits on its own marked line.
- [ ] **Step 3:** `git add` new files, then `bash build/scripts/project-index.sh`; commit the result.
- [ ] **Step 4:** Run `dotnet format --verify-no-changes`; expected: clean.
- [ ] **Step 5:** Commit `docs(files): document the Files module and its deployment`.

### Task 17: Verify everything

- [ ] **Step 1:** `dotnet build -c Release` then `dotnet test`; expected: all green (Docker running).
- [ ] **Step 2:** `bash build/scripts/template-smoke.sh`; then each of `--files false`, `--notifications false`, `--includeSample false`, `--caching memory`; expected: every run passes, the dead-reference check clean.
- [ ] **Step 3:** `bash build/scripts/template-smoke.sh --from-package --generate-only`; expected: pass (template excludes changed).
- [ ] **Step 4:** `docker build -f build/docker/Dockerfile -t api:local .` then `bash build/scripts/container-verify.sh api:local`; expected: pass, and the image uploads and serves a JPEG with the mounted volume.
- [ ] **Step 5:** Open the pull request titled `feat(files): add the Files module for media uploads`; the template-matrix legs run only on pushes to `main`, so dispatch `gh workflow run template-matrix.yml --ref feat/files-module` and confirm every leg is green before asking for a merge.
