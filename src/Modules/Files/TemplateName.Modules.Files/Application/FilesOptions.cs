using System.ComponentModel.DataAnnotations;
using TemplateName.Modules.Files.Domain.Files;

namespace TemplateName.Modules.Files.Application;

/// <summary>
/// The Files module's settings (section <c>Files</c>), validated when the host starts. The shipped <c>appsettings.json</c> carries every
/// default except the storage root, which each environment sets (<see cref="Local"/>), and the ffmpeg path, which is empty (video posters off) until an operator sets it; a value missing from every source is refused
/// rather than guessed, because a silent default for a size limit or a retention is a decision nobody made.
/// </summary>
internal sealed class FilesOptions : IValidatableObject
{
    internal const string SectionName = "Files";

    /// <summary>The only storage provider today.</summary>
    internal const string LocalProvider = "local";

    /// <summary>Extensions that a browser may render as active content; never allowed, whatever the configuration says.</summary>
    private static readonly string[] ScriptCapableExtensions = ["svg", "svgz", "html", "htm", "xhtml"];

    /// <summary>The storage provider; <c>local</c> (the file system) is the only one.</summary>
    public string Provider { get; set; } = LocalProvider;

    /// <summary>Where the local provider keeps the blobs.</summary>
    public LocalStorageOptions Local { get; set; } = new();

    /// <summary>What each kind of file accepts: its extensions and the largest size. Every <see cref="FileKind"/> needs an entry.</summary>
    public Dictionary<FileKind, FileKindOptions> Kinds { get; set; } = [];

    /// <summary>Limits for image processing.</summary>
    public ImageOptions Images { get; set; } = new();

    /// <summary>Poster frames for videos, made by an external ffmpeg program; off while <see cref="VideoOptions.FfmpegPath"/> is empty.</summary>
    public VideoOptions Video { get; set; } = new();

    /// <summary>The most bytes one user may keep in files that are not deleted.</summary>
    public long MaxBytesPerUser { get; set; }

    /// <summary>How long deleted and quarantined files are kept before the cleanup job purges them.</summary>
    public FilesRetentionOptions Retention { get; set; } = new();

    /// <summary>The folder an unset root resolves to in Development and Testing: under the system temp path.</summary>
    internal static string DevelopmentRootPath() => Path.GetFullPath(Path.Combine(Path.GetTempPath(), "TemplateName.Files"));

    /// <summary>
    /// The root the local provider writes to. Development and Testing (<paramref name="isDevelopmentOrTesting"/>) turn an unset root into
    /// <see cref="DevelopmentRootPath"/> and a relative one into a path under <paramref name="contentRootPath"/>. Elsewhere an unset root is
    /// <see langword="null"/>, a fully qualified one is returned normalised and any other (relative, or rooted without a drive) one is returned as written, so that
    /// <c>FilesStorageStartupCheck</c> can refuse it; a host that passed the check always gets an absolute path.
    /// </summary>
    internal string? ResolveRootPath(string contentRootPath, bool isDevelopmentOrTesting)
    {
        var configured = Local.RootPath?.Trim();
        if (string.IsNullOrEmpty(configured))
        {
            return isDevelopmentOrTesting ? DevelopmentRootPath() : null;
        }

        if (Path.IsPathFullyQualified(configured))
        {
            return Path.GetFullPath(configured);
        }

        return isDevelopmentOrTesting ? Path.GetFullPath(configured, contentRootPath) : configured;
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.Equals(Provider, LocalProvider, StringComparison.OrdinalIgnoreCase))
        {
            yield return Problem($"{nameof(Provider)} must be '{LocalProvider}' (the only storage provider today).", nameof(Provider));
        }

        var owners = new Dictionary<string, FileKind>(StringComparer.Ordinal);
        foreach (var kind in Enum.GetValues<FileKind>())
        {
            var path = $"{nameof(Kinds)}:{kind}";
            if (!Kinds.TryGetValue(kind, out var options) || options is null)
            {
                yield return Problem($"{path} is missing: every kind of file needs its extensions and a size limit.", nameof(Kinds));
                continue;
            }

            if (options.MaxBytes <= 0)
            {
                yield return Problem($"{path}:{nameof(FileKindOptions.MaxBytes)} must be greater than zero.", nameof(Kinds));
            }

            if (options.Extensions.Length == 0)
            {
                yield return Problem($"{path}:{nameof(FileKindOptions.Extensions)} must list at least one extension.", nameof(Kinds));
            }

            foreach (var extension in options.Extensions)
            {
                if (!IsBareLowerCase(extension))
                {
                    yield return Problem(
                        $"{path}:{nameof(FileKindOptions.Extensions)} entry '{extension}' must be letters and digits only, lower case, without a dot (for example 'jpg').",
                        nameof(Kinds));
                }
                else if (ScriptCapableExtensions.Contains(extension, StringComparer.Ordinal))
                {
                    yield return Problem(
                        $"{path}:{nameof(FileKindOptions.Extensions)} entry '{extension}' is refused: a browser can run script from it.",
                        nameof(Kinds));
                }
                else if (!owners.TryAdd(extension, kind) && owners[extension] != kind)
                {
                    yield return Problem(
                        $"{path}:{nameof(FileKindOptions.Extensions)} entry '{extension}' is also listed under {owners[extension]}; an extension belongs to one kind.",
                        nameof(Kinds));
                }
            }
        }

        if (Images.MaxPixels <= 0)
        {
            yield return Problem($"{nameof(Images)}:{nameof(ImageOptions.MaxPixels)} must be greater than zero.", nameof(Images));
        }

        if (Images.ThumbnailLongEdge <= 0)
        {
            yield return Problem($"{nameof(Images)}:{nameof(ImageOptions.ThumbnailLongEdge)} must be greater than zero.", nameof(Images));
        }

        if (Video.Timeout <= TimeSpan.Zero)
        {
            yield return Problem($"{nameof(Video)}:{nameof(VideoOptions.Timeout)} must be greater than zero.", nameof(Video));
        }
        else if (Video.Timeout > VideoOptions.MaxTimeout)
        {
            // A poster run holds the outbox lease (Outbox:LeaseDuration, one minute by default); see the Files module page, Video thumbnails.
            yield return Problem(
                $"{nameof(Video)}:{nameof(VideoOptions.Timeout)} may not be more than {VideoOptions.MaxTimeout:c}: a poster run holds the outbox lease.",
                nameof(Video));
        }

        if (Video.PosterOffset < TimeSpan.Zero)
        {
            yield return Problem($"{nameof(Video)}:{nameof(VideoOptions.PosterOffset)} may not be negative; use zero for the first frame.", nameof(Video));
        }

        if (Video.MaxFrameBytes <= 0)
        {
            yield return Problem($"{nameof(Video)}:{nameof(VideoOptions.MaxFrameBytes)} must be greater than zero.", nameof(Video));
        }

        if (Video.IsEnabled && !Path.IsPathFullyQualified(Video.FfmpegPath!.Trim()))
        {
            yield return Problem(
                $"{nameof(Video)}:{nameof(VideoOptions.FfmpegPath)} must be an absolute path to the ffmpeg program (no lookup through PATH), or empty to turn video posters off.",
                nameof(Video));
        }

        if (MaxBytesPerUser <= 0)
        {
            yield return Problem($"{nameof(MaxBytesPerUser)} must be greater than zero.", nameof(MaxBytesPerUser));
        }

        if (Retention.Deleted < TimeSpan.Zero)
        {
            yield return Problem(
                $"{nameof(Retention)}:{nameof(FilesRetentionOptions.Deleted)} may not be negative; use zero to turn the cleanup off.", nameof(Retention));
        }

        if (Retention.Quarantined < TimeSpan.Zero)
        {
            yield return Problem(
                $"{nameof(Retention)}:{nameof(FilesRetentionOptions.Quarantined)} may not be negative; use zero to turn the cleanup off.", nameof(Retention));
        }
    }

    private static bool IsBareLowerCase(string extension) =>
        extension.Length > 0 && extension.All(character => character is (>= 'a' and <= 'z') or (>= '0' and <= '9'));

    private static ValidationResult Problem(string message, string member) =>
        new($"{SectionName}:{message}", [member]);
}

/// <summary>Where the local provider keeps the blobs (section <c>Files:Local</c>).</summary>
internal sealed class LocalStorageOptions
{
    /// <summary>
    /// An absolute folder outside the site and the content root, which the deployment (never a deploy step) owns: the IIS script mirrors
    /// the publish folder over the site, so a store inside it would be erased. Unset in Development and Testing, which use a temp folder.
    /// </summary>
    public string? RootPath { get; set; }
}

/// <summary>One kind of file (section <c>Files:Kinds:{Kind}</c>).</summary>
internal sealed class FileKindOptions
{
    /// <summary>The accepted extensions: no dot, lower case; never <c>svg</c> or <c>html</c>.</summary>
    public string[] Extensions { get; set; } = [];

    /// <summary>The largest accepted file of this kind, in bytes.</summary>
    public long MaxBytes { get; set; }
}

/// <summary>Image processing limits (section <c>Files:Images</c>).</summary>
internal sealed class ImageOptions
{
    /// <summary>The most pixels (width times height) an image may have; a larger one is refused before it is decoded in full.</summary>
    public long MaxPixels { get; set; }

    /// <summary>The longer side of a generated thumbnail, in pixels.</summary>
    public int ThumbnailLongEdge { get; set; }
}

/// <summary>Video poster settings (section <c>Files:Video</c>); the feature is off while <see cref="FfmpegPath"/> is empty.</summary>
internal sealed class VideoOptions
{
    /// <summary>
    /// The absolute path to the ffmpeg program, never looked up through <c>PATH</c>. Empty turns the feature off; the template does not ship ffmpeg.
    /// </summary>
    public string? FfmpegPath { get; set; }

    /// <summary>The longest <see cref="Timeout"/> that is accepted.</summary>
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long one ffmpeg run may take before it is killed, at most <see cref="MaxTimeout"/>. A video gets up to two runs (the retry at the
    /// first frame), each followed by up to 10 s of waiting for the process tree to end, all inside one claim of the Files outbox, so the
    /// worst case is twice this plus 20 s; keep that under <c>Outbox:LeaseDuration</c> or another instance may process the same video.
    /// </summary>
    public TimeSpan Timeout { get; set; }

    /// <summary>How far into the video the poster frame is taken. Zero takes the first frame.</summary>
    public TimeSpan PosterOffset { get; set; }

    /// <summary>The most bytes ffmpeg may write as the poster frame; more is treated as a failed run.</summary>
    public long MaxFrameBytes { get; set; }

    /// <summary>Whether poster generation is on: an ffmpeg path is configured.</summary>
    public bool IsEnabled => !string.IsNullOrWhiteSpace(FfmpegPath);
}

/// <summary>How long soft-deleted and quarantined files are kept (section <c>Files:Retention</c>, ADR 0028).</summary>
internal sealed class FilesRetentionOptions
{
    /// <summary>How long a deleted file is kept after it was deleted. Zero turns the cleanup of deleted files off.</summary>
    public TimeSpan Deleted { get; set; }

    /// <summary>How long a quarantined file is kept after it was quarantined. Zero turns the cleanup of quarantined files off.</summary>
    public TimeSpan Quarantined { get; set; }
}
