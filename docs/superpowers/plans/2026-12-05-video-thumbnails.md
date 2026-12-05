# Video Thumbnails Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let a newly uploaded MP4 or WebM get a thumbnail through an optional poster step that runs a project-installed ffmpeg, off until `Files:Video:FfmpegPath` is set.

**Architecture:** An `IVideoPosterGenerator` interface in the Files module's Application layer with a no-op default; the existing outbox handler calls it for `FileKind.Video` and turns the returned still frame into the thumbnail with the existing `IImageProcessor`. An optional `FfmpegVideoPosterGenerator` (Infrastructure, no new package) launches ffmpeg as a locked-down child process; every poster failure is non-fatal.

**Tech Stack:** ASP.NET Core 10, the module's outbox and `IImageProcessor` (SkiaSharp), `System.Diagnostics.Process`, xUnit v3 with NSubstitute and `FakeTimeProvider`, a small fake-ffmpeg test helper program.

**Spec:** `docs/superpowers/specs/2026-12-05-video-thumbnails-design.md`

**Setup:** Work in the worktree `C:\w\vt` (branch `feat/video-thumbnails`, from main `f58d8ae`); it holds the spec and this plan uncommitted, so the controller commits both first (`docs(files): add the video thumbnails spec and plan`). Task 1 needs a real ffmpeg: if none is installed the implementer stops and the controller must get the owner's approval before anything is downloaded.

## Global Constraints

- `TemplateName` is the placeholder; never hard-code a project name.
- Tests are written first and are green; warnings are errors in Release (`dotnet build -c Release`); no `DateTime.Now`/`UtcNow` (inject `TimeProvider`); cancellation token last and named `cancellationToken`; `[LoggerMessage]` for logs (CA1848 is an error); Application never references Infrastructure.
- No new project in `src/`, no new NuGet package. The only new project is the test helper `tests/TemplateName.Tests.FakeFfmpeg`.
- Off by default: `Files:Video:FfmpegPath` empty. When set it must be an absolute path to an existing file; never a lookup through `PATH`.
- Defaults (verbatim): `Timeout` `00:00:30`, `PosterOffset` `00:00:01`, `MaxFrameBytes` `16777216`. `Timeout` greater than zero; `PosterOffset` zero or more; `MaxFrameBytes` greater than zero.
- ffmpeg is started with `ProcessStartInfo.ArgumentList` (never a shell), no standard input, `BelowNormal` priority; the demuxer is forced per detected type (`video/mp4`, `video/webm`) and only the `file` protocol is allowed; one frame, scaled so neither side exceeds 1280 px, as PNG on standard output; seek before the input; if the video is shorter than the offset and no frame comes out, retry once at offset 0.
- The whole process tree is killed at `Files:Video:Timeout` and on cancellation; output is capped at `Files:Video:MaxFrameBytes`; standard error is read with a small cap; the output must start with the PNG signature; the image processor's pixel cap still applies.
- A startup check runs when the path is set: the file must exist and `ffmpeg -version` must run within 10 seconds, else the host refuses to start.
- A poster failure (ffmpeg missing, crash, timeout, unreadable video, bad or over-cap frame) is non-fatal: one `[LoggerMessage]` warning and the video ends `Available` without a thumbnail (`ThumbnailStorageKey` null). Only cancellation propagates. A video's `Width` and `Height` stay `NULL`.
- No API, database or error-code change. Switch markers are on-only, never an `#else`, never inside a `///` comment; copy the neighbours' marker form. Shared pages that name the feature put it on its own marked line. After any marked-region change run the smoke with `--files false`.
- Commit headers are Conventional Commits, at most 72 characters, scope `files`; never `--no-verify`. Run `git add` for new files, then `bash build/scripts/project-index.sh`, and commit its output when tests, config keys or source files with paired tests change.

## Review Focus

Failure modes the spec implies but a straight reading would not test; each has its test in the named task.

1. ffmpeg writes a lot to standard error before the frame: a reader that drains only standard output deadlocks. The run must finish inside the timeout (Task 6).
2. A truncated PNG with a valid signature (ffmpeg killed mid-write or a bad exit): the video still ends `Available`, no thumbnail, no retry loop (Tasks 4 and 6).
3. The video path contains spaces or non-ASCII characters (this machine's root is `...\Lee Jia Le\...`): the input argument must equal the exact path (Task 6).
4. Host shutdown while ffmpeg runs: the process is gone afterwards and `OperationCanceledException` propagates, so the outbox retries (Tasks 4 and 6).
5. Argument order: `-protocol_whitelist` and `-f` must come before `-i`, or ffmpeg ignores them for that input (Task 6).

## File Structure

`src/Modules/Files/TemplateName.Modules.Files/`: `Application/Abstractions/ILocalFilePathResolver.cs`, `Application/Processing/{IVideoPosterGenerator,NoVideoPosterGenerator,VideoPosterException}.cs`, `Application/FilesOptions.cs` (adds `VideoOptions`), `Infrastructure/Video/{FfmpegArguments,FfmpegProcess,FfmpegVideoPosterGenerator,FfmpegStartupCheck}.cs`. Tests mirror under `tests/TemplateName.UnitTests/Files/` and `tests/TemplateName.IntegrationTests/Files/`; the helper is `tests/TemplateName.Tests.FakeFfmpeg/`.

---

### Task 1: Measure ffmpeg and settle the open points (no production code)

**Files:** Modify `docs/superpowers/specs/2026-12-05-video-thumbnails-design.md` (add a "Measured" section).

**Produces:** the final ffmpeg argument list and the measured facts every later task relies on.

- [ ] **Step 1:** Run `where ffmpeg` (Windows) and look for one under common install folders. If none: STOP with status NEEDS_CONTEXT naming the candidate sources (a Windows static build; a static Linux build or the `mwader/static-ffmpeg` image) so the controller can ask the owner to approve a download into a scratch folder.
- [ ] **Step 2:** With that ffmpeg create fixtures in a scratch folder: a 3 s 640x360 MP4 with the index at the start and one with it at the end (use the `mpeg4` video encoder, which every build has), a WebM, a 0.5 s MP4, and a text file `#EXTM3U\n#EXTINF:1,\nfile:///<some local file>` named `.mp4`.
- [ ] **Step 3:** Run the design's invocation (`-nostdin -hide_banner -loglevel error -protocol_whitelist file -ss <offset> -f <demuxer> -i <file> -frames:v 1 -an -sn -dn -vf <scale> -f image2pipe -c:v png pipe:1`) on each fixture and record exit code, whether stdout starts with the PNG signature, wall time, and output size. Measure: seeking before the input on the index-at-end MP4; the 0.5 s clip at offset 1 (expect exit 0 and zero bytes); a 4K source scaled to at most 1280 px on both sides (fix the exact `scale` filter); the playlist file with the forced demuxer (must fail) and without it (shows the attack the forcing prevents), and a playlist entry pointing at an `http://` URL with and without `-protocol_whitelist file`.
- [ ] **Step 4:** Check whether the Windows build starts with an empty environment (`ProcessStartInfo.Environment.Clear()`); if it needs variables such as `SystemRoot`, record the smallest set.
- [ ] **Step 5:** Run the static Linux binary in `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra` as `--user 1654` with `--entrypoint` set to the binary (the image has no shell); record that it starts.
- [ ] **Step 6:** Write the confirmed argument list, the demuxer names per type, the scale filter, the environment finding, the short-clip behaviour and the chiseled-image result into the spec's "Measured" section, and correct any "from design" statement they disprove. Commit `docs(files): record the measured ffmpeg invocation`.

### Task 2: The fake-ffmpeg test helper

**Files:** Create `tests/TemplateName.Tests.FakeFfmpeg/TemplateName.Tests.FakeFfmpeg.csproj` and `Program.cs`, `tests/TemplateName.UnitTests/Files/Video/FakeFfmpegHarness.cs`, `tests/TemplateName.UnitTests/Files/Video/FakeFfmpegHarnessTests.cs`; Modify `TemplateName.slnx` (tests folder, inside a `files` marker), `tests/TemplateName.UnitTests/TemplateName.UnitTests.csproj` and `tests/TemplateName.IntegrationTests/TemplateName.IntegrationTests.csproj` (reference plus a copy of the helper's output into `$(OutDir)fake-ffmpeg/`, inside `files` markers), `.template.config/template.json` (add `tests/TemplateName.Tests.FakeFfmpeg/**` to the `(!files)` exclusion), `build/scripts/template-smoke.sh` (its `files` expect list, if it enumerates shipped paths).

**Interfaces — Produces:** `enum FakeFfmpegScenario { Png, Sleep, ExitNonZero, HugeOutput, Junk, Empty, EmptyUnlessOffsetZero, ChattyStderrThenPng }`; `sealed class FakeFfmpeg : IDisposable` with `string Path`, `IReadOnlyList<string> ReceivedArguments { get; }` (the last run), `int Runs`; `static FakeFfmpeg FakeFfmpegHarness.Create(FakeFfmpegScenario scenario, byte[]? frame = null)`. The helper reads `scenario.txt` and `frame.png` next to itself, appends each run's arguments to `args.txt`, and answers `-version` with `ffmpeg version fake` and exit 0. Each `Create` copies the helper into its own temp folder whose path contains a space.

- [ ] **Step 1:** Write `FakeFfmpegHarnessTests`: `Png_scenario_writes_the_frame_to_standard_output`, `Arguments_are_recorded_in_order`, `Sleep_scenario_runs_until_it_is_killed`, `Version_is_answered`, `The_folder_path_contains_a_space`.
- [ ] **Step 2:** Run them; expected: FAIL (types missing).
- [ ] **Step 3:** Create the helper (a console project, `net10.0`, no packages) and the harness; wire the references, copy target, slnx entry and exclusion. Regenerate lock files only for the new project (`dotnet restore`).
- [ ] **Step 4:** Run them; expected: PASS. Run `bash build/scripts/template-smoke.sh --generate-only --files false --output C:/w/vt2` (short path); expected: passes and the output has no `FakeFfmpeg`.
- [ ] **Step 5:** `git add`, `bash build/scripts/project-index.sh`, commit `test(files): add a fake ffmpeg helper for the video poster tests`.

### Task 3: Options, validation, defaults and docs rows

**Files:** Modify `Application/FilesOptions.cs`, `src/Host/TemplateName.Api/appsettings.json` (inside the existing `files` block), `docs/services/api.md` (the Files rows, inside their markers); Test `tests/TemplateName.UnitTests/Files/FilesOptionsTests.cs`.

**Interfaces — Produces:** `FilesOptions.Video` of type `internal sealed class VideoOptions { string? FfmpegPath; TimeSpan Timeout; TimeSpan PosterOffset; long MaxFrameBytes; bool IsEnabled => !string.IsNullOrWhiteSpace(FfmpegPath); }`, validated with the existing `Problem(...)` style.

- [ ] **Step 1:** Add tests: `Shipped_video_settings_are_off_and_have_the_documented_defaults` (reads the shipped file: empty path, `00:00:30`, `00:00:01`, `16777216`), `Video_timeout_must_be_positive`, `Video_poster_offset_may_be_zero_but_not_negative`, `Video_max_frame_bytes_must_be_positive`, `A_relative_ffmpeg_path_is_refused`, `An_empty_ffmpeg_path_is_valid_and_not_enabled`.
- [ ] **Step 2:** Run `dotnet test tests/TemplateName.UnitTests --filter FilesOptionsTests`; expected: the new cases FAIL.
- [ ] **Step 3:** Add `VideoOptions`, the validation, the appsettings block and the `docs/services/api.md` rows (`Video:FfmpegPath`, `Video:Timeout`, `Video:PosterOffset`, `Video:MaxFrameBytes`).
- [ ] **Step 4:** Re-run the class and the architecture `DocumentationTests`; expected: PASS.
- [ ] **Step 5:** Index regenerate and commit `feat(files): add the Files:Video options`.

### Task 4: The poster interface, the no-op default and the handler

**Files:** Create `Application/Processing/IVideoPosterGenerator.cs`, `NoVideoPosterGenerator.cs`, `VideoPosterException.cs`; Modify `Application/Processing/FileUploadedDomainEventHandler.cs`, `FilesModule.cs`; Test `tests/TemplateName.UnitTests/Files/Processing/FileUploadedDomainEventHandlerTests.cs`.

**Interfaces — Produces:** `internal interface IVideoPosterGenerator { Task<Stream?> CreatePosterAsync(string storageKey, string detectedContentType, CancellationToken cancellationToken); }` (a PNG still, or `null` when no poster applies; throws `VideoPosterException` for a failure); `internal sealed class VideoPosterException(string message, Exception? inner = null) : Exception`; `NoVideoPosterGenerator` returns `null`. The handler constructor gains `IVideoPosterGenerator videoPosterGenerator`.

- [ ] **Step 1:** Add handler tests (substituted generator, real `ImageProcessor`, `RecordingLogger`): `Video_without_a_poster_stays_available_without_a_thumbnail` (also keeps `Document_and_video_become_available_untouched` green); `Video_with_a_poster_gets_a_thumbnail_and_no_dimensions` (thumbnail blob exists, `ThumbnailStorageKey` set, `Width` and `Height` null, size and checksum unchanged); `A_generator_failure_is_not_fatal` (warning logged, `Available`, no thumbnail); `A_frame_over_the_pixel_cap_is_not_fatal`; `A_truncated_frame_is_not_fatal` (Review Focus 2); `Cancellation_propagates_and_nothing_is_saved` (Review Focus 4); `A_redelivered_video_does_nothing`; `A_failed_save_deletes_the_video_thumbnail`.
- [ ] **Step 2:** Run the class; expected: FAIL (constructor and types missing).
- [ ] **Step 3:** Implement. In the `FileKind.Video` branch, run the generator and `imageProcessor.ReencodeAsync(frame, "image/png", cancellationToken)` inside one `try` whose `catch` takes every exception except `OperationCanceledException`, logs one warning and goes to `MarkAvailable(file.SizeBytes, file.ChecksumSha256, null, null, null)`; a null from the processor is the over-cap case (warn, same outcome); only `ImageResult.Thumbnail` is kept (dispose `Reencoded`). The thumbnail write and the save sit outside that `try` and follow the image path: write under `FileStorageKeys.NewFinal`, `MarkAvailable(..., null, null, thumbnailKey)`, delete the thumbnail with `CancellationToken.None` and rethrow if the save fails. Register `TryAddSingleton<IVideoPosterGenerator, NoVideoPosterGenerator>()` in `FilesModule`.
- [ ] **Step 4:** Run the class and the whole Files unit tests; expected: PASS.
- [ ] **Step 5:** Index regenerate and commit `feat(files): add the video poster hook to processing`.

### Task 5: The local path resolver

**Files:** Create `Application/Abstractions/ILocalFilePathResolver.cs`; Modify `Infrastructure/Storage/LocalFileStorage.cs`, `FilesModule.cs`; Test `tests/TemplateName.UnitTests/Files/Storage/LocalFileStorageTests.cs`.

**Interfaces — Produces:** `internal interface ILocalFilePathResolver { bool TryGetPath(string storageKey, out string path); }`, implemented by `LocalFileStorage`: false (never an exception) for an invalid key shape or a missing file, else the absolute path under the root. `FilesModule` registers one `LocalFileStorage` singleton as both `IFileStorage` and `ILocalFilePathResolver`.

- [ ] **Step 1:** Add tests: `TryGetPath_returns_the_file_inside_the_root`, `TryGetPath_is_false_for_a_missing_file`, `TryGetPath_is_false_for_hostile_keys` (the same hostile keys the storage tests already use: `../x`, `/etc/x`, `C:\x`, `tmp/../../x`, `.partial/<guid>`), `TryGetPath_never_throws`.
- [ ] **Step 2:** Run the class; expected: FAIL.
- [ ] **Step 3:** Implement with the existing strict key check and `Resolve`; register the single instance.
- [ ] **Step 4:** Run `LocalFileStorageTests` and the architecture tests; expected: PASS.
- [ ] **Step 5:** Index regenerate and commit `feat(files): let local storage report a blob's file path`.

### Task 6: The ffmpeg poster generator

**Files:** Create `Infrastructure/Video/FfmpegArguments.cs`, `FfmpegProcess.cs`, `FfmpegVideoPosterGenerator.cs`; Test `tests/TemplateName.UnitTests/Files/Video/FfmpegArgumentsTests.cs`, `FfmpegVideoPosterGeneratorTests.cs`.

**Interfaces — Consumes:** Task 1's argument list, Task 2's `FakeFfmpegHarness`, Task 3's `VideoOptions`, Task 4's `IVideoPosterGenerator` and `VideoPosterException`, Task 5's `ILocalFilePathResolver`. **Produces:** `static IReadOnlyList<string>? FfmpegArguments.Build(string inputPath, string detectedContentType, TimeSpan offset)` (null for a type other than `video/mp4` and `video/webm`); `static Task<FfmpegRunResult> FfmpegProcess.RunAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, long maxOutputBytes, CancellationToken cancellationToken)` with `record FfmpegRunResult(int ExitCode, byte[] Output, string ErrorText, FfmpegRunOutcome Outcome)` and `enum FfmpegRunOutcome { Completed, TimedOut, OutputTooLarge }`; `FfmpegVideoPosterGenerator(IOptions<FilesOptions>, IFileStorage, ILocalFilePathResolver, ILogger<FfmpegVideoPosterGenerator>) : IVideoPosterGenerator`.

- [ ] **Step 1:** Write `FfmpegArgumentsTests`: demuxer per type (`mov,mp4,m4a,3gp,3g2,mj2` and `matroska,webm`, as Task 1 confirmed), `-protocol_whitelist file` and `-f` both before `-i` (Review Focus 5), `-ss` before `-i`, the offset formatted invariantly, one frame and no audio, subtitle or data, the scale filter, output to `pipe:1`, an unsupported type returns null, and the path is one argument even with spaces and quotes.
- [ ] **Step 2:** Write `FfmpegVideoPosterGeneratorTests` against the fake: `Png_scenario_returns_the_frame`; `Non_zero_exit_throws_VideoPosterException`; `Junk_output_throws` (no PNG signature); `Output_over_the_cap_throws_and_the_process_is_gone`; `Timeout_kills_the_process_tree_and_throws`; `Cancellation_kills_the_process_and_propagates` (Review Focus 4: afterwards no process of the fake remains); `Chatty_stderr_does_not_deadlock` (Review Focus 1); `Empty_output_retries_once_at_offset_zero` (`EmptyUnlessOffsetZero`: two runs, second with `-ss 0`); `Empty_output_after_the_retry_throws` (`Empty`: exactly two runs, then `VideoPosterException`); `A_path_with_spaces_is_passed_exactly` (Review Focus 3); `The_copy_fallback_deletes_its_temporary_file` (the resolver returns false, the storage stream is copied, the temp file is gone after); `The_environment_is_cleared_and_stdin_is_closed`. Add one `Real_ffmpeg_makes_a_poster_from_an_mp4` that is skipped unless the environment variable `FFMPEG_PATH` points at a file (it first makes an MP4 with the `mpeg4` encoder).
- [ ] **Step 3:** Run both classes; expected: FAIL.
- [ ] **Step 4:** Implement. `FfmpegProcess` reads standard output and standard error concurrently (stderr capped at 4 KiB), enforces the output cap while reading, kills with `Kill(entireProcessTree: true)` on timeout or cancellation, and sets `BelowNormal` inside a try. The generator resolves the input path (`TryGetPath`, else a temp copy deleted in `finally`), builds the arguments, runs, checks outcome, exit code and the PNG signature, retries once at offset 0 when the output is empty, and returns the frame as a `MemoryStream`; failures throw `VideoPosterException` with the trimmed error text.
- [ ] **Step 5:** Run the classes (with `FFMPEG_PATH` set to Task 1's ffmpeg for the real one); expected: PASS. Index regenerate and commit `feat(files): make video posters with ffmpeg`.

### Task 7: Startup check, conditional registration and the end-to-end test

**Files:** Create `Infrastructure/Video/FfmpegStartupCheck.cs`; Modify `FilesModule.cs`; Test `tests/TemplateName.UnitTests/Files/Video/FfmpegStartupCheckTests.cs`, `tests/TemplateName.IntegrationTests/Files/VideoThumbnailTests.cs`.

**Interfaces — Produces:** `FfmpegStartupCheck(IOptions<FilesOptions>, ILogger<FfmpegStartupCheck>) : IHostedService`, registered always, doing nothing while `Video.IsEnabled` is false; the `IVideoPosterGenerator` registration becomes a factory that picks `FfmpegVideoPosterGenerator` when `IOptions<FilesOptions>.Value.Video.IsEnabled` and `NoVideoPosterGenerator` otherwise, evaluated at resolution (options bind lazily so test overrides apply).

- [ ] **Step 1:** Write unit tests: off does nothing; a missing file throws `InvalidOperationException` naming `Files:Video:FfmpegPath`; a program that exits non-zero for `-version` throws; one that sleeps past 10 seconds throws (use a shortened timeout seam); a good fake passes.
- [ ] **Step 2:** Write the integration tests (Docker; copy the `HostWith` pattern from `UploadTests.cs`, do not refactor it): `Mp4_gets_a_webp_thumbnail_when_ffmpeg_is_configured` (fake `Png` scenario; upload an MP4, dispatch the Files outbox as `ProcessingTests` does, assert `Available`, `ThumbnailStorageKey` set, `Width` and `Height` null, and `GET /api/v1/files/{id}/thumbnail` answers 200 `image/webp`), `Mp4_has_no_thumbnail_when_ffmpeg_is_not_configured`, `A_failing_ffmpeg_still_leaves_the_video_available` (`ExitNonZero`), `A_bad_path_refuses_to_start_the_host`.
- [ ] **Step 3:** Run the new classes; expected: FAIL.
- [ ] **Step 4:** Implement the check and the factory registration.
- [ ] **Step 5:** Run the new classes, the Files unit tests, the Files integration tests and `HostTests`; expected: PASS. Index regenerate and commit `feat(files): enable video posters when ffmpeg is configured`.

### Task 8: Docs, ADR 0045 and deployment notes

**Files:** Create `docs/adr/0045-video-poster-with-ffmpeg.md`; Modify `docs/modules/files.md`, `docs/deployment/docker.md`, `docs/deployment/iis.md`, `docs/deployment/production-checklist.md`, `docs/architecture/overview.md` and `docs/README.md` (the ADR rows, marked), `docs/superpowers/specs/2026-12-05-video-thumbnails-design.md` (status "implemented").

- [ ] **Step 1:** In `files.md` add a "Video thumbnails" section (what it does, the flow, off by default, the `Files:Video:*` rows, the failure rules, security, known limits) and update the "out of scope" and "Known limits" lines that said video processing is not done.
- [ ] **Step 2:** Add the install recipes and checklist lines on marked `files` lines in the three deployment pages: Docker (the final image has no shell: copy a static ffmpeg binary in a build stage, set `Files__Video__FfmpegPath`, run it as the image user), IIS (install outside the site folder, give the app-pool identity read and execute, set the path), run as a low-privilege account, keep ffmpeg updated, licence note (LGPL or GPL by build; not shipped).
- [ ] **Step 3:** Write ADR 0045 (running a program on untrusted input: the forced demuxer, the `file` protocol, no shell, limits, non-fatal failure, no bundling) and register it where ADRs are listed, on marked lines; run the architecture `DocumentationTests`.
- [ ] **Step 4:** `bash build/scripts/template-smoke.sh --generate-only --files false --output C:/w/vt3` and `--generate-only`; expected: both pass with the dead-reference check clean. Index regenerate and commit `docs(files): document video thumbnails and ADR 0045`.

### Task 9: Verify everything

- [ ] **Step 1:** `dotnet build -c Release` then `dotnet test --no-build -c Release` (Docker running), with `FFMPEG_PATH` set to Task 1's ffmpeg so the real-ffmpeg test runs; expected: all green. `dotnet format --verify-no-changes` and `bash build/scripts/project-index.sh --check` clean.
- [ ] **Step 2:** `bash build/scripts/template-smoke.sh` (all on) and `--files false`; expected: both pass, dead-reference check clean.
- [ ] **Step 3:** `bash build/scripts/template-smoke.sh --from-package --generate-only`; expected: pass (the helper is excluded under `(!files)`).
- [ ] **Step 4:** Open the pull request titled `feat(files): add optional video thumbnails through ffmpeg` (the controller, with the owner's go-ahead).
