using System.ComponentModel;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TemplateName.Modules.Files.Application;

namespace TemplateName.Modules.Files.Infrastructure.Video;

/// <summary>
/// Refuses to start the host when <c>Files:Video:FfmpegPath</c> is set but does not name a working ffmpeg: the (trimmed) path must be an
/// existing file and <c>ffmpeg -version</c> must run and exit 0 within 10 seconds, so a typo or a missing install surfaces at the deploy
/// and not at the first video upload. While the path is empty (the feature is off) it does nothing. It logs the first line of the version
/// output once. A hosted service, so the <c>migrate</c> mode, which builds the host and never starts it, is not subject to it (the rule of
/// ADR 0042). The failure message never carries ffmpeg's raw output: standard error is reduced to one short line without control characters.
/// </summary>
/// <remarks><c>versionTimeout</c> replaces the 10 seconds in tests only; the container leaves it at its default.</remarks>
internal sealed partial class FfmpegStartupCheck(
    IOptions<FilesOptions> options,
    ILogger<FfmpegStartupCheck> logger,
    TimeSpan? versionTimeout = null) : IHostedService
{
    private const string Setting = FilesOptions.SectionName + ":Video:FfmpegPath";
    private const string Documentation = "docs/services/api.md, section Files";

    // The version text of a real ffmpeg is a few kilobytes; anything near this is not one.
    private const long MaxVersionBytes = 64 * 1024;

    private static readonly TimeSpan DefaultVersionTimeout = TimeSpan.FromSeconds(10);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var video = options.Value.Video;
        if (!video.IsEnabled)
        {
            return;
        }

        var path = (video.FfmpegPath ?? string.Empty).Trim();
        if (!File.Exists(path))
        {
            throw Failure($"'{path}' is not an existing file");
        }

        var timeout = versionTimeout ?? DefaultVersionTimeout;
        FfmpegRunResult result;
        try
        {
            result = await FfmpegProcess.RunAsync(path, ["-version"], timeout, MaxVersionBytes, cancellationToken);
        }
        catch (Exception exception) when (exception is Win32Exception or FileNotFoundException or UnauthorizedAccessException
            or InvalidOperationException)
        {
            throw Failure($"'{path}' could not be started ({exception.GetType().Name})", exception);
        }

        switch (result.Outcome)
        {
            case FfmpegRunOutcome.TimedOut:
                throw Failure($"'{path}' did not answer -version within {timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} seconds");
            case FfmpegRunOutcome.OutputTooLarge:
                throw Failure($"'{path}' wrote more than {MaxVersionBytes} bytes for -version, so it is not ffmpeg");
        }

        if (result.ExitCode != 0)
        {
            var detail = FfmpegVideoPosterGenerator.Sanitise(result.ErrorText);
            throw Failure($"'{path}' exited with exit code {result.ExitCode} for -version" + (detail.Length > 0 ? ": " + detail : string.Empty));
        }

        LogReady(logger, FirstLine(result.Output));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static InvalidOperationException Failure(string reason, Exception? inner = null)
        => new($"{Setting} {reason}: set it to the absolute path of a working ffmpeg, or leave it empty to turn video posters off ({Documentation}).", inner);

    /// <summary>The first non-empty line of <paramref name="output"/>, sanitised and bounded like ffmpeg's standard error.</summary>
    private static string FirstLine(byte[] output)
    {
        var text = Encoding.UTF8.GetString(output);
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
        return FfmpegVideoPosterGenerator.Sanitise(line);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Video posters are on: {Version}")]
    private static partial void LogReady(ILogger logger, string version);
}
