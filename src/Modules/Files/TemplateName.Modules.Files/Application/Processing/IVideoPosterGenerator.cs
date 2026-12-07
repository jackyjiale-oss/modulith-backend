namespace TemplateName.Modules.Files.Application.Processing;

/// <summary>
/// Takes one still frame from an uploaded video, which the upload's outbox handler turns into the video's thumbnail. The default,
/// <see cref="NoVideoPosterGenerator"/>, makes none; a project installs ffmpeg and configures <c>Files:Video:FfmpegPath</c> to get one.
/// </summary>
internal interface IVideoPosterGenerator
{
    /// <summary>
    /// Returns a PNG still of the video stored under <paramref name="storageKey"/> (whose sniffed type is
    /// <paramref name="detectedContentType"/>), or <see langword="null"/> when no poster applies. Throws
    /// <see cref="VideoPosterException"/> for a failure of the poster itself, but other exceptions (<see cref="IOException"/>, storage errors,
    /// <see cref="ArgumentException"/>) can escape as well: a caller treats every exception that is not its own cancellation as a failure.
    /// The caller disposes the stream.
    /// </summary>
    Task<Stream?> CreatePosterAsync(string storageKey, string detectedContentType, CancellationToken cancellationToken);
}
