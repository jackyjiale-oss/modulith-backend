# 0044. File uploads: an optional Files module with a private local store, and SkiaSharp for images

- Status: Proposed
- Date: 2026-12-04
- Deciders: Lee Jia Le

## Context
`docs/blueprint-review.md` lists file storage as a deferred feature. The owner decided on 2026-12-04 to build it, as an optional module behind a generation switch like Notifications; the design is `docs/superpowers/specs/2026-12-04-media-uploads-design.md`. Four facts the design left open are settled here, because every later task depends on them: which image library, whether it runs in the chiseled non-root API image, whether a new template parameter is compatible with ADR 0043, and how IIS request limits are handled.

## Options considered
**Image library.** (1) ImageSharp (Six Labors); (2) Magick.NET (ImageMagick); (3) SkiaSharp.

**Storage shape.** (1) An internal `IFileStorage` with a Local provider inside the module; (2) a `Platform.FileStorage` building-block project; (3) presigned direct-to-storage uploads. **Upload shape.** (1) One streamed multipart request through the API; (2) chunked or resumable. **Access.** (1) Private, streamed by the API; (2) signed links. These follow the design's decisions 1 to 7 and are summarised under Decision.

Rejected, with the reason from the design: a separate storage project (justified only when it removes a NuGet dependency, as `Platform.Redis` does), direct-to-storage and chunked uploads (a later spec behind the same interface), signed links and public files (a bigger permission surface; the cost is that a browser `<video src>` cannot send a bearer token).

## Decision

### Image library: SkiaSharp 4.159.0, MIT
The terms were read on 2026-12-04:

- **SkiaSharp, MIT.** The package metadata of `SkiaSharp` 4.159.0 and of `SkiaSharp.NativeAssets.Linux.NoDependencies` 4.159.0 declare the licence expression `MIT` (`https://api.nuget.org/v3-flatcontainer/skiasharp/4.159.0/skiasharp.nuspec`); the repository's `LICENSE.md` is the MIT text, "free of charge", the only condition being that the notice is kept (`https://github.com/mono/SkiaSharp/blob/main/LICENSE.md`). No usage fee.
- **ImageSharp is dropped.** Its licence is the Six Labors Split License 1.0 (`https://github.com/SixLabors/ImageSharp/blob/main/LICENSE`). The recalled usage fee is **confirmed**: the Apache-2.0 grant covers a direct dependency only for a non-profit or a for-profit company or person under 1M USD annual gross revenue (or when the work is open source or only a transitive dependency); every other direct use needs the paid Six Labors Commercial License (`https://sixlabors.com/pricing`). A template whose projects may be commercial cannot ship it as a direct dependency without passing that obligation on, and the allow-list would need an ADR to admit it.
- **Magick.NET, Apache-2.0** (`https://github.com/dlemstra/Magick.NET/blob/main/License.txt`). Eligible, with no fee, but not chosen: it bundles the whole ImageMagick native library, a much larger decoder surface to feed untrusted uploads than a decode, re-encode and resize needs (a judgement; package size and advisory history were not measured). It is the fallback if SkiaSharp fails a later check.

`SkiaSharp` 4.159.0 (stable, the latest on nuget.org on 2026-12-04) and `SkiaSharp.NativeAssets.Linux.NoDependencies` 4.159.0 are pinned in `Directory.Packages.props` (Label `Files`). `SkiaSharp` for `net10.0` brings only the macOS and Win32 natives; the Linux natives are a separate package and must be referenced by the module (or the host) explicitly. The `NoDependencies` build is chosen over `SkiaSharp.NativeAssets.Linux` because it links no system library (the chiseled image has no package manager); it has no fontconfig support, which this module does not need (no text is drawn).

`nuget-license` (the `licenses` CI job's command, run with the repository's configuration) passes on the repository (exit 0), and run over a scratch project referencing both packages it lists `SkiaSharp`, `SkiaSharp.NativeAssets.Linux.NoDependencies`, `SkiaSharp.NativeAssets.macOS` and `SkiaSharp.NativeAssets.Win32`, all `MIT` by expression, and passes. No entry in `build/licenses/` was needed. The tool checks package metadata only; the third-party libraries compiled into `libSkiaSharp` (Skia itself, libjpeg-turbo, libpng, libwebp and others) are not checked package by package, and their notices were not read here.

### Native assets in the chiseled image: verified
A scratch console project (`net10.0`, `SkiaSharp` and the NoDependencies package, outside the repository) was published for `linux-x64` (framework-dependent; `libSkiaSharp.so`, 12.4 MB, lands next to the DLL) and run with `docker run --user 1654:1654 --entrypoint dotnet mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra` (image digest `sha256:34effe1dcde0312696c4d45bcb8782f8b3f8dbc7b05510e4c80b3d7ba23252b6`, runtime 10.0.15, user `app`, UID 1654, the image's own `APP_UID`). The program built a JPEG, spliced in an EXIF APP1 segment (an Orientation of 6 and a marker string in the Make tag) and appended a marker after the end-of-image marker, then read, re-encoded and thumbnailed it:

- the header-only check works before decoding: `SKCodec.Create` reports 1600x900, `Jpeg` and the EXIF origin `RightTop` without decoding the pixels (the `Files:Images:MaxPixels` check);
- the re-encoded JPEG contains neither the EXIF marker, an `Exif` APP1 header nor the trailing marker, and decodes again (origin `TopLeft`);
- a 320x180 WebP thumbnail was written (326 bytes); PNG and WebP encode and decode; the process exited 0.

**Orientation is lost on re-encode.** The decoded bitmap was still 1600x900 although the EXIF origin said to rotate it, and the output carries no orientation, so a phone photo would come out sideways. The processing step must read `SKCodec.EncodedOrigin` and rotate or flip the pixels before encoding; the plan's image-processing task needs a test for it. Not checked: GIF (and so animated GIF) handling, CMYK or 16-bit JPEG, a progressive or truncated JPEG, and memory use on a large image; the processing task tests them, and `Files:Images:MaxPixels` bounds the decode.

### ADR 0043 and a new template parameter: compatible
ADR 0043 was read in full. Its protected surface lists "every template parameter's name and accepted values (today `notifications`, `includeSample`, `caching` with `redis` and `memory`; `prefix`, `contracts`)" and its "Not breaking" list says: "adding a parameter, a value or an endpoint; changing a parameter's default (named in the release notes)". So a `files` parameter, default `true`, is a `feat` and a minor, not a `!`. The text confirms the design's inference; it is no longer an inference. Three consequences to keep:

- **A default-on parameter changes what a regeneration produces.** Generating again with the same arguments now includes Files. That is a "default" matter the ADR allows, not a break, but the release notes must say so and name `--files false`.
- **The `modulith-module` promise still binds.** From a 1.y release the item template must add a module to a project generated by any earlier 1.x release, which has no `files` switch and no Files module; nothing the module wiring needs may depend on one. The `module-compat` job covers this for the oldest and newest releases.
- **The OpenAPI gate** reports additions as compatible; the new endpoints and the two new `ErrorType` values (SharedKernel, `Web.Common`) are additive. ADR 0043's list of today's parameters is a dated example, not an enumeration to maintain; it is left as written.

### IIS request limits: documented and shipped, and a gap found in the existing host
`src/Host/TemplateName.Api` ships no `web.config`; `dotnet publish` generates one. Observed with SDK 10.0.401 on a scratch `Microsoft.NET.Sdk.Web` project:

- the generated file holds the `aspNetCore` handler and element only (`hostingModel="inprocess"`), no `requestLimits`;
- when the project has its own `web.config`, publish **keeps its other elements and adds the handler and `aspNetCore` element to it**. A `requestFiltering/requestLimits` element in the project's file reached the published file unchanged. So a shipped `web.config` is not overwritten by publish, and `docs/deployment/iis.md`'s sentence "A `web.config` is overwritten by every publish, so settings there would be lost" is true only for a project with none. The deployment script's `robocopy /MIR` copies the published `web.config` over the site, so a deployed limit is the published one.

Per Microsoft's upload documentation (`https://learn.microsoft.com/en-us/aspnet/core/mvc/models/file-uploads`, read 2026-12-04; **not run against a real IIS server here**):

- **IIS request filtering, `maxAllowedContentLength`**, defaults to 30,000,000 bytes (about 28.6 MB). A larger request is rejected by IIS with 404.13 before the application sees it. Setting `IHttpMaxRequestBodySizeFeature.MaxRequestBodySize` or `[RequestSizeLimit]` does **not** lift it.
- **`IISServerOptions.MaxRequestBodySize`**, the ASP.NET Core limit for in-process IIS, also defaults to 30,000,000 bytes. A per-request change through `IHttpMaxRequestBodySizeFeature` is honoured under in-process IIS as well as Kestrel.

**Decision.** `maxAllowedContentLength` **must be shipped**, not only documented, because the default fails any upload above about 28.6 MB with an error the application never sees and cannot translate, and a video cap will normally be larger than that. The module ships a `src/Host/TemplateName.Api/web.config` (on marked lines, in the switch's on-only region) whose `requestLimits` are scoped with `<location path="api/v1/files">` to the upload route only, so the IIS front line for every other endpoint stays at its default. Its value must be at least the largest `Files:Kinds:*:MaxBytes` plus multipart overhead; a project that raises a cap raises it too, and the module page and `docs/deployment/iis.md` say so. The upload endpoint raises its own ASP.NET Core limit through `IHttpMaxRequestBodySizeFeature` (the design already does this for Kestrel), which covers `IISServerOptions` as well. A reverse proxy in front (for example nginx, whose default body limit is small, from memory and not checked here) has its own limit; the repository ships no proxy configuration, so that one is **documented only**, in `docs/deployment/docker.md` and `iis.md`.

**A gap that predates this module.** The repository sets `Kestrel:Limits:MaxRequestBodySize` (10 MiB) and never configures `IISServerOptions`. Under in-process IIS the Kestrel limit does not apply, so the other endpoints accept up to 30,000,000 bytes there, not the 10 MiB `docs/services/api.md` states. Not changed by this ADR; recorded here as a follow-up, to confirm on a real server before it is reported as a defect.

### Storage and upload decisions (the design's table, in brief)
A `TemplateName.Modules.Files` module and `.Files.Contracts`, schema `files`, switch `files`, default on; an internal `IFileStorage` with a Local provider; streamed multipart, one file per request, per-kind limits; private files streamed by the API with Range support; a scan seam (pass-through by default), EXIF stripped by re-encoding and one thumbnail size; other modules attach by `FileId` through `IFileDirectory` and Files raises `FileDeletedIntegrationEvent`; no tenancy. The store's root must be outside the site and the content root, because the IIS script mirrors the publish folder over the site with `/MIR`.

**One file per request, in practice.** The endpoint streams the first file part into the store and never reads what follows it, so a second file part is ignored rather than refused: refusing it would mean reading past a file that is already stored, then deleting it again. Text fields before the file part are skipped (8 KiB each at most). The upload is not idempotent, because the idempotency middleware buffers and hashes the whole body.

## Consequences
- A new third-party dependency with a native library in the API image (about 12 MB on `linux-x64`). The image build, `container-verify.sh` and a project's own runtime identifier must carry the Linux natives; a project that publishes for another OS gets its natives from `SkiaSharp` itself (Windows, macOS) or needs the matching package.
- SkiaSharp 4.x is recent; a pin moves only with a check of the image run above and of the licence expression.
- The processing code owns the orientation fix and every decode limit; the library does neither.
- A shipped `web.config` is new template content under a switch marker, and the deployment pages change with it.
- The ADR stays Proposed until the module ships; the status moves to Accepted in the change that adds the module.

## Follow-ups
- Confirm the IIS limits, the shipped `web.config` and the 404.13 behaviour on a real IIS server (the manual checklist of `docs/deployment/iis.md`).
- Decide whether to set `IISServerOptions.MaxRequestBodySize` so the 10 MiB limit holds under IIS in-process.
- Amend ADR 0035 for the `files` switch (design, Template plumbing); that is done with the template plumbing, not here.
