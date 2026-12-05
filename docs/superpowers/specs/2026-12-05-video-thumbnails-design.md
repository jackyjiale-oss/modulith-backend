# Video thumbnails: an optional poster step in the Files module

Status: design approved in conversation 2026-12-05, awaiting review of this written spec. Next step after approval: the implementation plan (`superpowers:writing-plans`).

## Purpose

Today a video upload ends `Available` with `HasThumbnail = false`. This adds an optional step that takes one still frame from the video and stores it as the video's thumbnail, served from the existing `GET /api/v1/files/{id}/thumbnail` endpoint as `image/webp`, like image thumbnails. The step is off until a project installs ffmpeg and sets a path. This extends the Files module (ADR 0044, `docs/modules/files.md`); video processing was listed there as out of scope and is now taken on by the owner's decision.

Success looks like this: with ffmpeg configured, a newly uploaded MP4 or WebM becomes `Available` with `HasThumbnail = true` within the usual processing delay; with ffmpeg not configured, nothing changes; and a broken, slow or hostile video never blocks the upload, is never quarantined for this reason, and never gets ffmpeg to read anything but that file.

## Decisions taken

| # | Decision | Why |
|---|---|---|
| 1 | An `IVideoPosterGenerator` interface in the module's Application layer, a no-op default, and an optional ffmpeg implementation in Infrastructure; **no new project, no new NuGet package** | Same shape as the scan hook. A separate project is justified only when it removes a package dependency (blueprint-review); ffmpeg is a launched program |
| 2 | **The project installs ffmpeg**; the template ships only the code that runs it at `Files:Video:FfmpegPath` (empty = off), plus install recipes. Nothing bundled | No licence, image-size or update burden in the template; ffmpeg is LGPL or GPL depending on the build |
| 3 | A poster failure (ffmpeg missing, crash, timeout, unreadable video, bad or over-cap frame) is **non-fatal**: one warning, the video ends `Available` without a thumbnail. No quarantine, no outbox retry loop | A preview must not block or condemn the video. Only host shutdown (cancellation) propagates so the outbox retries |
| 4 | **New uploads only.** No backfill job and no regenerate endpoint | Chosen scope; videos uploaded before the path was set stay without a thumbnail |
| 5 | The frame is turned into the thumbnail by the **existing `IImageProcessor`** | Reuses the sRGB conversion, pixel cap, resize and WebP encoding; no new image code |
| 6 | ffmpeg is told the input format (forced demuxer) and may open only the `file` protocol | The upload is untrusted; this closes the known playlist and script tricks that make ffmpeg read other files or URLs |
| 7 | No new API error code and no API or database change | A poster failure is never shown to the user; `HasThumbnail` and `ThumbnailStorageKey` already exist |
| 8 | A video's `Width` and `Height` stay `NULL` | The frame is scaled down for safety, so its size is not the video's size (this changes the first design note, which would have used the frame's size) |

## Units

- **`IVideoPosterGenerator`** (Application): `Task<Stream?> CreatePosterAsync(string storageKey, string detectedContentType, CancellationToken cancellationToken)`. Returns a PNG still, or `null` for "no poster". The content type lets the implementation force the demuxer (`video/mp4`, `video/webm`).
- **`NoVideoPosterGenerator`** (Application): returns `null`. Registered while `Files:Video:FfmpegPath` is empty.
- **`ILocalFilePathResolver`** (Application): `bool TryGetPath(string storageKey, out string path)`, implemented by `LocalFileStorage`. A storage that cannot give a path (a future cloud provider) returns false.
- **`FfmpegVideoPosterGenerator`** (Infrastructure, internal): reads the video in place through the resolver, else copies it to a temporary file first and deletes the copy afterwards. Registered when the path is set.
- **`FileUploadedDomainEventHandler`** (existing): the non-image branch calls the generator for `FileKind.Video`.

## Flow for a video

1. The existing handler checks the file is still `Scanning` and the blob exists, and runs the scanner (all unchanged).
2. For `FileKind.Video` it calls `CreatePosterAsync`. Null (or no ffmpeg): `MarkAvailable(size, checksum, null, null, null)`, as today.
3. A frame: `IImageProcessor.ReencodeAsync(frame, "image/png")`; only `ImageResult.Thumbnail` is kept (the re-encoded copy is disposed). The thumbnail is written under `FileStorageKeys.NewFinal(now)`, then `MarkAvailable(size, checksum, null, null, thumbnailKey)`. If the save fails the thumbnail is deleted, as for images.
4. If the generator or the image processor fails, `MarkAvailable` without a thumbnail after one `[LoggerMessage]` warning with the file id and a trimmed message. "Fails" means any exception except cancellation, an `ImageProcessingException`, or a null result from the processor (the pixel cap). Cancellation is the one case that propagates, so the outbox retries after a host shutdown.

## The ffmpeg invocation

(Exact flags are fixed against a real ffmpeg in the plan's first task; they are recorded here from design, not yet measured.)

- Started with `ProcessStartInfo.ArgumentList` (never a shell), environment cleared, `BelowNormal` priority, no standard input.
- Input: `-nostdin -hide_banner -loglevel error`, `-protocol_whitelist file`, `-f <demuxer for the detected type>` before `-i <path>`; seek `-ss <PosterOffset>` before the input for a fast seek.
- Output: one frame, no audio, subtitles or data streams, scaled so neither side exceeds 1280 px, as PNG on standard output. If the video is shorter than the offset and no frame comes out, retry once at offset 0.
- Limits: `Files:Video:Timeout` (the whole process tree is killed at the deadline); the PNG output is read with a cap of `Files:Video:MaxFrameBytes`, beyond which the run is a failure; standard error is read with a small cap for the log; the output must start with the PNG signature; the image processor's pixel cap still applies before decoding.

## Configuration (`Files:Video:*`, in the host's appsettings, off by default)

| Key | Default | Rule |
|---|---|---|
| `FfmpegPath` | empty | empty = off; otherwise an absolute path to an existing file. No lookup through `PATH` |
| `Timeout` | `00:00:30` | greater than zero |
| `PosterOffset` | `00:00:01` | zero or more |
| `MaxFrameBytes` | `16777216` | greater than zero |

A startup check runs when `FfmpegPath` is set: the file must exist and `ffmpeg -version` must run within 10 seconds, otherwise the host refuses to start (setting the path is an explicit choice). Options are validated on start like the other `Files` options.

## Security

The input is an untrusted upload and ffmpeg is a large native program. Mitigations: forced demuxer and file-only protocol (decision 6), no shell, cleared environment, timeout with tree kill, output and error caps, PNG signature check, the existing pixel cap, and a non-fatal failure path so a crafted file can at worst cost its own thumbnail. Residual risk: an ffmpeg vulnerability in the MP4 or WebM demuxers or the decoders. The docs tell operators to run the process as a low-privilege account, keep ffmpeg updated, and treat the setting as opt-in. No seccomp or container sandbox is applied by the template.

## Tests (written first)

- Handler (unit, fakes): video with no generator result stays `Available` with no thumbnail; with a poster it stores a thumbnail and sets `ThumbnailStorageKey`; a generator exception, an over-cap frame and an `ImageProcessingException` each end `Available` without a thumbnail and log the warning; a cancellation propagates; a redelivered message does nothing; a failed save deletes the thumbnail.
- `FfmpegVideoPosterGenerator`: unit tests on the argument list (demuxer per type, `file` protocol only, seek before input, no shell, offset); behaviour tests against a small fake `ffmpeg` helper program built in the test tree that can return a PNG, sleep forever, exit non-zero, write too much, write non-PNG bytes, or write nothing (retry at offset 0); the timeout kill and the output cap are proven this way on any machine. One extra test runs a real ffmpeg when an environment variable points at one and is skipped otherwise.
- Startup check and options: off, missing path, relative path, a program that does not run, bad timeout, offset or frame cap.
- Integration (Docker, fake ffmpeg configured): an uploaded MP4 ends `Available` with `HasThumbnail = true` and the thumbnail endpoint returns `image/webp`; with the generator off, the same upload has no thumbnail.

## Docs, ADR and template plumbing

- A "Video thumbnails" section in `docs/modules/files.md`, the `Files:Video:*` rows in `docs/services/api.md` and the config index, a production-checklist item, and install recipes: Docker (the final image has no shell, so copy a static ffmpeg binary in and set the path) and IIS (install ffmpeg outside the site folder and give the app-pool identity read and execute permission). A licence note that the template does not ship ffmpeg.
- A new ADR 0045 for running a program on untrusted input.
- No new switch. The fake-ffmpeg helper project and its tests are excluded under the existing `(!files)` modifier of `template.json`; shared docs that name the feature sit on marked lines.
- Compatibility: additive; new config keys off by default; no API or database change; ships as a `feat(files)` minor release.

## Open points, settled in the plan's first task

- The exact ffmpeg flags and the scale filter, measured on a real ffmpeg on Windows and in a Linux container; that `-ss` before the input is fast for MP4 files whose index is at the end; that a too-short video gives exit code 0 with no frame (so the retry is needed).
- That a static ffmpeg binary runs as the chiseled image's non-root user.
- How the helper project is built and located by the tests on Windows and Linux (the apphost for the RID).

## Out of scope

Backfill of existing videos, a regenerate endpoint, video duration or metadata, transcoding, animated previews, hardware acceleration, bundling ffmpeg in the template, cloud poster services, and any change to image processing.
