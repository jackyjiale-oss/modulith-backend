# Video thumbnails: an optional poster step in the Files module

Status: implemented (approved 2026-12-05; built on the branch `feat/video-thumbnails` from the plan `docs/superpowers/plans/2026-12-05-video-thumbnails.md`). The decision record is ADR 0045 (`docs/adr/0045-video-poster-with-ffmpeg.md`) and the module page is `docs/modules/files.md`, "Video thumbnails". Details the build settled beyond the text below: the forced demuxers are the single names `mov` and `matroska`, the retry at offset 0 happens only when `PosterOffset` is above zero, and the configured path is trimmed before every use.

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
| 6 | ffmpeg is told the input format (forced demuxer) and may open only the `file` protocol | The upload is untrusted; measured on ffmpeg 9.1: without the forced demuxer a text file reads another local file through the `ffconcat` demuxer (any file name, a sibling in the same storage folder) or an HLS playlist (when named `.m3u8`); the forced demuxer stops both, the `file`-only whitelist is defence in depth (see "Measured") |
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

The flags below are the design; they were run against a real ffmpeg and the confirmed argument list, demuxer names and scale filter are in "Measured" next.

- Started with `ProcessStartInfo.ArgumentList` (never a shell), environment cleared, `BelowNormal` priority, no standard input.
- Input: `-nostdin -hide_banner -loglevel error`, `-protocol_whitelist file`, `-f <demuxer for the detected type>` before `-i <path>`; seek `-ss <PosterOffset>` before the input for a fast seek.
- Output: one frame, no audio, subtitles or data streams, scaled so neither side exceeds 1280 px (and never upscaled), as PNG on standard output. If no frame comes out (exit code 0 and zero bytes: the video is shorter than the offset, or the frame at the offset is damaged), retry once at offset 0.
- Limits: `Files:Video:Timeout` (the whole process tree is killed at the deadline); the PNG output is read with a cap of `Files:Video:MaxFrameBytes`, beyond which the run is a failure; standard error is read with a small cap for the log; the output must start with the PNG signature; the image processor's pixel cap still applies before decoding.

## Measured

Measured on 2026-12-05 with ffmpeg 9.1 (`9.1-essentials_build-www.gyan.dev`, gcc 16.2.0, `--enable-gpl --enable-version3`, libvpx and mpeg4 encoders present) on Windows 11 Pro 10.0.26300.9974, and the static Linux ffmpeg 9.1 of the `mwader/static-ffmpeg` image (gcc 15.2.0 Alpine, also GPL) in `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra`. Fixtures were made with the `mpeg4` and `libvpx`/`libvpx-vp9` encoders (the Windows build has both). Every Windows run was started through `System.Diagnostics.Process` with `ArgumentList` and a cleared environment, the way the generator will start it; times are wall times of the whole process, so they include a cold start of about 330 ms.

**Confirmed argument list** (one element per argument; the single quotes belong to the filter syntax and are passed as they are, no shell is involved):

```
-nostdin -hide_banner -loglevel error -protocol_whitelist file -ss <offset> -f <demuxer> -i <path>
-frames:v 1 -an -sn -dn
-vf scale=w='min(1280,iw)':h='min(1280,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2
-f image2pipe -c:v png pipe:1
```

- **Demuxers (`-f`)**: MP4 `mov` (the demuxer is named `mov,mp4,m4a,3gp,3g2,mj2`; `mov` and `mp4` both work), WebM `matroska` (named `matroska,webm`; `matroska` and `webm` both work, VP8 and VP9 alike). Forcing the wrong one fails with exit code non-zero and no output (WebM as `mov`: "moov atom not found"; MP4 as `matroska`: "EBML header parsing failed"). The template uses `mov` for `video/mp4` and `matroska` for `video/webm`.
- **`-ss`**: accepts seconds (`1`, `0.5`) and `hh:mm:ss[.f]`; the generator passes invariant-culture seconds. Before `-i`, `-ss` is a keyframe seek: on a 90 s 1280x720 MP4 (59 MB) it took 340 to 470 ms at offsets 1, 45 and 85 s, with the index at the end as with it at the start, whereas `-ss` after `-i` grew with the offset (360 to 430 ms at 1 s, 570 to 660 ms at 45 s, 760 to 880 ms at 85 s; three runs each). The design's seek before the input is confirmed.
- **Scale filter**: the expression above keeps both sides at most 1280, never upscales, keeps the aspect ratio and makes both sides even. 3840x2160 gives 1280x720 (177,994 bytes), 2160x3840 gives 720x1280, 3000x1002 gives 1280x428, 2000x500 gives 1280x320, a 160x90 source stays 160x90 (14,649 bytes). The same expression gives 1280x720 for the 4K source on Linux. A comma inside the filter needs the single quotes (or a backslash); a bare `min(1280,iw)` would split the filter chain.
- **PNG on standard output**: `-f image2pipe -c:v png pipe:1` gives one clean PNG (starts with `89 50 4E 47 0D 0A 1A 0A`, ends with the `IEND` chunk, decodes at the expected size) on Windows and Linux; `image2` and `apng` were not needed. A 640x360 frame is 47 to 62 KB; the 4K source scaled to 1280x720 is about 178 KB, so the default `MaxFrameBytes` of 16 MiB is far above a normal frame. The PNG bytes differ between Windows and Linux builds (61,581 against 59,799 for the same fixture), so tests must not compare bytes.
- **Exit codes and empty output**: success is exit code 0 with a PNG. A clip shorter than the offset (0.5 s at offset 1, or a 3 s clip at offset 3 or 5) gives **exit code 0 and zero bytes**, and the retry at offset 0 then gives a frame (58,988 bytes), so the retry is needed. A truncated MP4 whose index is present but whose frame at the offset is damaged also gives exit code 0 and zero bytes. A file that is not a video (empty, random bytes, an MP4 cut before its index) gives a non-zero exit code and no output: `-1094995529` as .NET sees it on Windows (that is 0xBEBBB1B7), `183` on Linux; a missing file `-2` on Windows and `254` on Linux. The generator treats any non-zero exit code as a failure and exit code 0 with no PNG as "no frame" (retry once at offset 0, then no poster). A video that also has an audio track gives the same frame.
- **Forced demuxer against the playlist tricks** (fixtures: text files, with and without a `.mp4` extension, that point at a valid local MPEG-TS file, or at `http://127.0.0.1:9/`, which is unroutable, so no request left the machine): with `-f mov` or `-f matroska` every one of them **fails** (non-zero exit, no output, "moov atom not found" / "EBML header parsing failed"), with and without `-protocol_whitelist file`, on Windows and Linux. Without the forced demuxer: an `ffconcat` text file (`ffconcat version 1.0` / `file target.ts`, a relative name, which its default safe mode allows) is probed by content and **works under any name, including none**: ffmpeg returned a frame of the other local file, with or without `-protocol_whitelist file` (so a hostile upload could put the frame of a neighbouring blob, which lives in the same month folder, into its own thumbnail). An HLS playlist (`#EXTM3U` with `#EXT-X-TARGETDURATION`, `#EXT-X-MEDIA-SEQUENCE`, `#EXTINF`) named `.m3u8` is also read as a playlist and returned a frame of the local target; ffmpeg 9.1 does not probe an HLS playlist whose file name has another extension or none ("Not detecting m3u8/hls with non standard extension and non standard mime type"), and storage keys have no extension, so only the concat route is open in production on this version (older ffmpeg builds were not tested). The plain two-line playlist (`#EXTM3U`, `#EXTINF`, entry) the plan sketched is not an HLS playlist for ffmpeg at all. For the `http://` entry: with the playlist read as HLS, ffmpeg refuses it with "Protocol 'http' not on whitelist 'file'!" with `-protocol_whitelist file`, and also without the option, because ffmpeg 9.1 already sets the default whitelist `file,crypto,data` when the input is a local file; with `-protocol_whitelist file,http,tcp` it does try to connect (positive control against 127.0.0.1:9). So the forced demuxer is the control that matters, and the explicit whitelist is defence in depth that keeps the rule independent of the build's default. (For the Windows fixtures an entry must be written `file:C:/path`; `file:///C:/path` does not open on Windows.)
- **Empty environment**: the Windows `ffmpeg.exe` starts and works with a completely empty environment (`ProcessStartInfo` environment cleared: no `SystemRoot`, no `PATH`, no `TEMP`; checked that the variables are really absent in the child); every Windows measurement above was made that way. No variable is needed, so the generator clears the environment and adds nothing back. The paths with spaces and non-ASCII characters (`...\Lee Jia Le é\vidéo 1.mp4`) work as one argument.
- **Static Linux binary in the chiseled image**: the 150,430,784-byte static `ffmpeg` of `mwader/static-ffmpeg` (copied out with `docker create` and `docker cp`) runs in `aspnet:10.0-noble-chiseled-extra` as `--user 1654` with `--entrypoint` set to the bind-mounted binary (the image has no shell) and `--network none`: `-version` exits 0, and every case above behaved as on Windows (MP4 and WebM frames, a 4K source scaled to 1280x720, the short clip giving exit code 0 and no bytes, the playlist and concat tricks failing when the demuxer is forced and working when it is not). The image's environment holds only `PATH` and the .NET variables; a fully empty environment was not tried on Linux (no `env` in the image), the static binary does not read any. The binary is GPL (built with `--enable-gpl --enable-version3`), a fact for the licence note in the docs.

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

## Open points

- Settled (see "Measured"): the exact ffmpeg flags and the scale filter; `-ss` before the input is fast for MP4 files whose index is at the end; a too-short video gives exit code 0 with no frame, so the retry is needed.
- Settled (see "Measured"): a static ffmpeg binary runs as the chiseled image's non-root user.
- Open, settled in the plan's second task: how the helper project is built and located by the tests on Windows and Linux (the apphost for the RID).

## Out of scope

Backfill of existing videos, a regenerate endpoint, video duration or metadata, transcoding, animated previews, hardware acceleration, bundling ffmpeg in the template, cloud poster services, and any change to image processing.
