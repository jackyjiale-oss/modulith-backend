using System.ComponentModel;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TemplateName.Modules.Files.Application;
using TemplateName.Modules.Files.Application.Abstractions;
using TemplateName.Modules.Files.Application.Processing;

namespace TemplateName.Modules.Files.Infrastructure.Video;

/// <summary>
/// The <see cref="IVideoPosterGenerator"/> that runs the ffmpeg program at <c>Files:Video:FfmpegPath</c> (spec "Video thumbnails"). The
/// video is read in place when the storage can give a path (<see cref="ILocalFilePathResolver"/>), else copied to a temporary file that is
/// deleted afterwards. ffmpeg is told the format (<see cref="FfmpegArguments"/>) and run with the limits of <see cref="FfmpegProcess"/>.
/// When the run gives no frame (a video shorter than <c>Files:Video:PosterOffset</c>, or a damaged frame there) it is tried once more at
/// the first frame. Every failure is a <see cref="VideoPosterException"/> whose message never carries ffmpeg's raw output: standard error
/// is reduced to one short line without control characters, because a crafted video can make ffmpeg echo any text and the message is logged.
/// </summary>
internal sealed partial class FfmpegVideoPosterGenerator(
    IOptions<FilesOptions> options,
    IFileStorage storage,
    ILocalFilePathResolver resolver,
    ILogger<FfmpegVideoPosterGenerator> logger) : IVideoPosterGenerator
{
    // The most characters of ffmpeg's standard error that go into an exception message.
    private const int MaxErrorTextLength = 200;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public async Task<Stream?> CreatePosterAsync(string storageKey, string detectedContentType, CancellationToken cancellationToken)
    {
        if (!FfmpegArguments.IsSupported(detectedContentType))
        {
            return null;
        }

        var video = options.Value.Video;
        var executable = (video.FfmpegPath ?? string.Empty).Trim();
        string? copyFolder = null;
        try
        {
            if (!resolver.TryGetPath(storageKey, out var input))
            {
                // An unpredictable name, created owner-only (0700) on Unix.
                copyFolder = Directory.CreateTempSubdirectory("TemplateName.Ffmpeg-").FullName;
                input = await CopyAsync(storageKey, copyFolder, cancellationToken);
            }

            var result = await RunAsync(executable, input, detectedContentType, video.PosterOffset, video, cancellationToken);
            if (result is { Outcome: FfmpegRunOutcome.Completed, ExitCode: 0, Output.Length: 0 } && video.PosterOffset > TimeSpan.Zero)
            {
                LogRetryAtStart(logger, storageKey);
                result = await RunAsync(executable, input, detectedContentType, TimeSpan.Zero, video, cancellationToken);
            }

            return new MemoryStream(Frame(result, video), writable: false);
        }
        finally
        {
            if (copyFolder is not null)
            {
                DeleteCopy(copyFolder);
            }
        }
    }

    /// <summary>Turns control, separator and format characters into spaces, collapses spaces and keeps at most 200 characters (whole text elements) of ffmpeg's standard error.</summary>
    internal static string Sanitise(string errorText)
    {
        var builder = new StringBuilder(Math.Min(errorText.Length, 4096));
        var lastWasSpace = true;
        foreach (var character in errorText)
        {
            var isSpace = character == ' ' || IsUnsafe(character);
            if (isSpace)
            {
                if (!lastWasSpace)
                {
                    builder.Append(' ');
                }
            }
            else
            {
                builder.Append(character);
            }

            lastWasSpace = isSpace;
        }

        var text = builder.ToString().Trim();
        if (text.Length <= MaxErrorTextLength)
        {
            return text;
        }

        // Cut where a whole text element ends, so no surrogate pair or combining sequence is split.
        var length = 0;
        while (length < text.Length)
        {
            var next = StringInfo.GetNextTextElementLength(text, length);
            if (length + next > MaxErrorTextLength)
            {
                break;
            }

            length += next;
        }

        return text[..length].TrimEnd();
    }

    // Control characters (C0, DEL, C1), line and paragraph separators, and format characters (bidi overrides and isolates, zero-width
    // characters, the byte order mark): each could forge or disguise a log line.
    private static bool IsUnsafe(char character) =>
        char.IsControl(character)
        || char.GetUnicodeCategory(character) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    private static async Task<FfmpegRunResult> RunAsync(
        string executable,
        string input,
        string detectedContentType,
        TimeSpan offset,
        VideoOptions video,
        CancellationToken cancellationToken)
    {
        var arguments = FfmpegArguments.Build(input, detectedContentType, offset)!;
        try
        {
            return await FfmpegProcess.RunAsync(executable, arguments, video.Timeout, video.MaxFrameBytes, cancellationToken);
        }
        catch (Exception exception) when (exception is Win32Exception or FileNotFoundException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            throw new VideoPosterException("ffmpeg could not be started", exception);
        }
    }

    private static byte[] Frame(FfmpegRunResult result, VideoOptions video)
    {
        switch (result.Outcome)
        {
            case FfmpegRunOutcome.TimedOut:
                throw new VideoPosterException(string.Create(CultureInfo.InvariantCulture, $"ffmpeg timed out after {video.Timeout:c}"));
            case FfmpegRunOutcome.OutputTooLarge:
                throw new VideoPosterException(string.Create(CultureInfo.InvariantCulture, $"ffmpeg wrote more than {video.MaxFrameBytes} bytes"));
        }

        if (result.ExitCode != 0)
        {
            var error = Sanitise(result.ErrorText);
            throw new VideoPosterException(error.Length == 0
                ? string.Create(CultureInfo.InvariantCulture, $"ffmpeg exited with code {result.ExitCode}")
                : string.Create(CultureInfo.InvariantCulture, $"ffmpeg exited with code {result.ExitCode}: {error}"));
        }

        if (result.Output.Length == 0)
        {
            throw new VideoPosterException("ffmpeg produced no frame");
        }

        if (!result.Output.AsSpan().StartsWith(PngSignature))
        {
            throw new VideoPosterException("ffmpeg output is not a PNG");
        }

        return result.Output;
    }

    /// <summary>Copies the blob to a new GUID-named file (no extension: the demuxer is forced) in <paramref name="folder"/>, which exists.</summary>
    private async Task<string> CopyAsync(string storageKey, string folder, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N"));
        await using var source = await storage.OpenReadAsync(storageKey, cancellationToken);
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        await source.CopyToAsync(target, cancellationToken);
        return path;
    }

    private void DeleteCopy(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogCopyNotDeleted(logger, exception, folder);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "ffmpeg gave no frame of {StorageKey} at the poster offset; trying the first frame")]
    private static partial void LogRetryAtStart(ILogger logger, string storageKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete the temporary copy of a video in {Folder}")]
    private static partial void LogCopyNotDeleted(ILogger logger, Exception exception, string folder);
}
