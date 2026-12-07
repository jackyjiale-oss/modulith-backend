using System.Globalization;

namespace TemplateName.Modules.Files.Infrastructure.Video;

/// <summary>
/// The ffmpeg command line that takes one poster frame, as measured on ffmpeg 9.1 (spec "Video thumbnails", "Measured"). Every entry is one
/// argument for <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>; no shell is involved, so nothing is quoted or escaped (the
/// single quotes of the scale filter are the filter's own syntax). The demuxer is forced from the sniffed type and only the <c>file</c>
/// protocol is allowed, both before <c>-i</c>: without the forced demuxer an uploaded text file can make ffmpeg read another local file
/// (an <c>ffconcat</c> or HLS playlist).
/// </summary>
internal static class FfmpegArguments
{
    // Neither side above 1280 px, never upscaled, aspect ratio kept, both sides even. The quotes keep the commas inside one filter.
    private const string ScaleFilter = "scale=w='min(1280,iw)':h='min(1280,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2";

    /// <summary>Whether a video of this sniffed type can get a poster (MP4 and WebM).</summary>
    internal static bool IsSupported(string? detectedContentType) => DemuxerFor(detectedContentType) is not null;

    /// <summary>
    /// The arguments that write one PNG frame of <paramref name="inputPath"/>, taken <paramref name="offset"/> into the video, to standard
    /// output; <see langword="null"/> for a type other than <c>video/mp4</c> and <c>video/webm</c>.
    /// </summary>
    internal static IReadOnlyList<string>? Build(string inputPath, string detectedContentType, TimeSpan offset)
    {
        var demuxer = DemuxerFor(detectedContentType);
        if (demuxer is null)
        {
            return null;
        }

        ArgumentException.ThrowIfNullOrEmpty(inputPath);
        return
        [
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-protocol_whitelist", "file",
            "-ss", offset.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-f", demuxer,
            "-i", inputPath,
            "-frames:v", "1", "-an", "-sn", "-dn",
            "-vf", ScaleFilter,
            "-f", "image2pipe", "-c:v", "png", "pipe:1",
        ];
    }

    // The single demuxer names (not ffmpeg's lists "mov,mp4,m4a,3gp,3g2,mj2" and "matroska,webm"): measured to work, and narrower.
    private static string? DemuxerFor(string? detectedContentType) => detectedContentType switch
    {
        "video/mp4" => "mov",
        "video/webm" => "matroska",
        _ => null,
    };
}
