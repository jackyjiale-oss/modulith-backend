# 0045. Video thumbnails: running ffmpeg, a native program, on an untrusted upload

- Status: Accepted
- Date: 2026-12-07
- Deciders: Lee Jia Le

## Context
The Files module (ADR 0044) left a video `Available` with no thumbnail, and listed video processing as out of scope. The owner decided on 2026-12-05 to take one piece of it on: a still frame from a newly uploaded MP4 or WebM, stored as the video's thumbnail. The design is `docs/superpowers/specs/2026-12-05-video-thumbnails-design.md`; the commands and figures below were measured on ffmpeg 9.1 (a Windows build and a static Linux build in the chiseled non-root API image) and are in that spec's "Measured" section.

Decoding video needs a native program, and the input is an untrusted upload. This is the first time the template runs another program on user-supplied bytes, so the decision is less "which tool" than "how to run a program on untrusted input, and what the template promises about it".

## Options considered
**Decoder.** (1) ffmpeg, launched as a child process; (2) a managed or bundled library (an ImageSharp-style decoder, or a NuGet wrapper that carries ffmpeg's natives); (3) a separate worker service that does the decoding.

**Who owns the binary.** (1) The project installs it and the template only runs it; (2) the template bundles a binary in the repository, the package or the image.

**When it fails.** (1) Non-fatal: the video stays `Available` without a thumbnail; (2) quarantine the video or retry through the outbox until it works.

Rejected, with the reason:

- **A managed image decoder.** SkiaSharp (ADR 0044) and the managed decoders decode still images, not MP4 or WebM video; none of them turns a video into a frame.
- **Bundling ffmpeg** (in the repository, the NuGet package or the image). ffmpeg is LGPL or GPL by build (the measured builds were GPL: `--enable-gpl --enable-version3`), so shipping one would put licence terms on every generated project and on the template's own redistribution; it would also make the template responsible for ffmpeg's security updates, for a native program that parses untrusted video, and add about 150 MB to the image (the measured static Linux binary is 150,430,784 bytes).
- **A separate worker service or project.** It would isolate the parser better, but it adds a deployable, a queue and a second set of operations for a preview. Decision 1 of the design keeps it in the Files module (a separate project is justified only when it removes a package dependency, `docs/blueprint-review.md`). Deferred, not excluded: the interface below is the seam where a worker would plug in.
- **Quarantine or retry on a poster failure.** A preview must not condemn or block a video; a retry loop on a crafted file is a denial of service on the outbox.

## Decision

### A plug-in interface with a no-op default, and ffmpeg optional and project-installed
`IVideoPosterGenerator` (Files, Application layer) returns a PNG still or "none"; `NoVideoPosterGenerator` returns none and is registered while `Files:Video:FfmpegPath` is empty. `FfmpegVideoPosterGenerator` (Infrastructure, no new project, no new NuGet package) is registered when the path is set. **The project installs ffmpeg** and names it by absolute path; the template never looks it up through `PATH`, ships nothing, and documents the install for Docker (a static binary copied into the chiseled final image, run as the image user) and IIS (outside the site folder, Read and Execute for the pool identity). The existing outbox handler calls the generator for `FileKind.Video` and turns the frame into the thumbnail with the existing `IImageProcessor` (sRGB, pixel cap, WebP), so there is no new image code. A video's `Width` and `Height` stay `NULL`: the frame is scaled down, so its size is not the video's.

### How the program is run on untrusted input
- **A forced demuxer.** The input format is not probed: `-f mov` for the detected `video/mp4` and `-f matroska` for `video/webm`, before `-i`. Measured: without it, an uploaded text file made ffmpeg read another local file through the `ffconcat` demuxer (under any name) or an HLS playlist (named `.m3u8`); with it, every playlist, concat and `http://` fixture failed on Windows and Linux. The module's own content check (ADR 0044) already decided what the file is.
- **Only the `file` protocol**: `-protocol_whitelist file` before `-i`. Defence in depth: ffmpeg 9.1 already defaults to `file,crypto,data` for a local input, and the explicit list keeps the rule independent of the build's default.
- **No shell, no inherited environment.** `ProcessStartInfo.ArgumentList` with one entry per argument (the path is one argument, spaces and non-ASCII included), `UseShellExecute` off, the environment cleared (ffmpeg needs none, measured on Windows), standard input closed, `BelowNormal` priority, a fresh empty working folder deleted afterwards. A storage that cannot give a local path makes the generator copy the blob to a temporary file first (`ILocalFilePathResolver`).
- **Limits.** `Files:Video:Timeout` (default 30 s, at most 5 minutes, validated on start) kills the whole process tree, as do the output cap and cancellation, and the call waits (at most 10 s) for the tree to end; standard output is capped at `Files:Video:MaxFrameBytes` (16 MiB) and must start with the PNG signature; standard error is read concurrently (a reader that drains only standard output deadlocks) and capped at 4 KiB, and reaches the log only as one short sanitised line. One frame, scaled so neither side exceeds 1280 px, never upscaled, as PNG on standard output; seek before the input, retried once at offset 0 only when the first run gives exit code 0 and no bytes and `PosterOffset` is above zero. **Memory is not a limit the template sets**: only time, standard output and standard error are capped; the pixel cap of the image processor sees the scaled frame, not what ffmpeg needs to decode the video. `-max_pixels` and `-threads 1` were not measured and are not used (possible future hardening); the operator's container or application pool memory limit is the control.
- **A start-up check.** With the path set, the host refuses to start unless the file exists and `ffmpeg -version` exits 0 within 10 seconds (setting the path is an explicit choice, and a typo should surface at the deploy).
- **Non-fatal failure.** Any poster failure (missing program, crash, timeout, unreadable video, bad or over-cap frame, a frame the image processor cannot decode) logs one warning and the video ends `Available` with no thumbnail. Only cancellation propagates, so the outbox retries after a host shutdown. No API, database or error-code change.
- **New uploads only.** No backfill job and no regenerate endpoint; videos uploaded before the path was set keep no thumbnail.

### What the template does not claim
The forced demuxer and the protocol list close the routes that were measured. They do not make ffmpeg safe: an MP4 can carry a data reference (`dref`) that names another local file (ffmpeg's `enable_drefs`, which follows it, is off by default and the template does not enable it, but the route was not tested), and ffmpeg is a large native parser whose own vulnerabilities are the residual risk. The process runs with the API's own permissions; the template applies no seccomp profile or container sandbox. A link someone places inside the storage root is followed, as for every storage operation (ADR 0044). The documentation therefore tells operators to run the API under a low-privilege account, to keep ffmpeg updated and to treat the setting as opt-in, and states these limits plainly.

## Consequences
- **The poster runs inside the outbox lease.** One video takes up to two runs of `Files:Video:Timeout` plus up to 10 s each to settle, in the worst case `2 x Timeout + 20 s` (80 s by default), while the dispatcher claims a whole batch under one `Outbox:LeaseDuration` (default 1 minute, shared by every module). A run that outlasts the lease lets another instance process the same video (`FileObject` has no concurrency token: the last save wins and the other thumbnail blob is left to the orphan sweep) and holds up the rest of its batch. The template validates a 5-minute ceiling on the timeout (a larger value also breaks the timer) but does not check the coupling to the lease, because the default timeout does not fit the default lease in the worst case and the lease belongs to every module; the documentation tells the operator to keep `2 x Timeout + 20 s` below the lease.
- **ffmpeg's memory is the operator's to limit.** The template caps time and output only; a container memory limit or the pool's private memory limit is needed.
- The template runs a native program on user input for the first time, behind an off-by-default setting; a project that turns it on owns ffmpeg's installation, updates and licence. The docs say the measured builds were GPL and that a build may be LGPL or GPL; the template ships none, and the project checks the terms of the build it distributes.
- A poster step can fail for many reasons and says so only in the log: a user sees a video without a thumbnail, never an error.
- The temp-copy fallback costs temporary disk up to `Files:Kinds:Video:MaxBytes` (500 MiB by default) for each video processed at the same time; the local store does not need it. A program that outlives the kill could leave a `TemplateName.Ffmpeg-*` folder in the temp folder, and nothing sweeps it.
- A test helper project, `tests/TemplateName.Tests.FakeFfmpeg`, stands in for ffmpeg so the limits (timeout, tree kill, caps, retry, cleared environment) are proven on any machine; one test runs a real ffmpeg when `FFMPEG_PATH` names one. It is excluded with the Files module under `--files false`.
- Compatible with ADR 0043: new configuration keys, off by default; no API, parameter or database change; a `feat(files)` minor.

## Follow-ups
- A sandbox for the process (a separate worker, a container with a restricted profile) if a project needs stronger isolation than a low-privilege account.
- Backfill and a regenerate endpoint, if the owner wants thumbnails for earlier videos.
