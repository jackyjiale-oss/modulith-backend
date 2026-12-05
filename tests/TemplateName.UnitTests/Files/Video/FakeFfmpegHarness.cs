using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TemplateName.UnitTests.Files.Processing;

namespace TemplateName.UnitTests.Files.Video;

/// <summary>What the fake ffmpeg (tests/TemplateName.Tests.FakeFfmpeg) does when it is started.</summary>
internal enum FakeFfmpegScenario
{
    /// <summary>Writes the frame to standard output and exits 0.</summary>
    Png,

    /// <summary>Starts a grandchild process and sleeps until it is killed.</summary>
    Sleep,

    /// <summary>Exits 3 with a message on standard error and nothing on standard output.</summary>
    ExitNonZero,

    /// <summary>Writes at least 64 MiB starting with the PNG signature to standard output.</summary>
    HugeOutput,

    /// <summary>Writes 200 bytes that do not start with the PNG signature and exits 0.</summary>
    Junk,

    /// <summary>Exits 0 with no output (what ffmpeg does for a video shorter than the offset).</summary>
    Empty,

    /// <summary>Exits 0 with no output unless the offset after -ss is zero, then behaves like <see cref="Png"/>.</summary>
    EmptyUnlessOffsetZero,

    /// <summary>Writes 1 MiB to standard error, then the frame to standard output: a deadlock probe for a caller that reads one pipe at a time.</summary>
    ChattyStderrThenPng,
}

/// <summary>
/// One fake ffmpeg in its own temporary folder (the path contains a space on purpose). The tests read back what the last run saw;
/// disposing deletes the folder.
/// </summary>
internal sealed class FakeFfmpeg : IDisposable
{
    private readonly string _folder;

    internal FakeFfmpeg(string folder, string path)
    {
        _folder = folder;
        Path = path;
    }

    /// <summary>The absolute path of the program, to start it by.</summary>
    public string Path { get; }

    /// <summary>The arguments of the last run, one entry per argument (empty before the first run).</summary>
    public IReadOnlyList<string> ReceivedArguments => ReadRuns().LastOrDefault() ?? [];

    /// <summary>How many times the program was started (a <c>-version</c> run counts).</summary>
    public int Runs => ReadRuns().Count;

    /// <summary>The number of environment variables the last run saw.</summary>
    public int EnvironmentVariableCount => int.Parse(File.ReadAllText(InFolder("env.txt")), CultureInfo.InvariantCulture);

    /// <summary>Whether the last run found standard input at end-of-file at once.</summary>
    public bool StdinWasClosed => File.ReadAllText(InFolder("stdin.txt")) == "closed";

    /// <summary>The id of the grandchild the <see cref="FakeFfmpegScenario.Sleep"/> scenario started; null before it did, and in other scenarios.</summary>
    public int? ChildProcessId
    {
        get
        {
            var file = InFolder("child.pid");
            if (!File.Exists(file))
            {
                return null;
            }

            return int.TryParse(File.ReadAllText(file), CultureInfo.InvariantCulture, out var id) ? id : null;
        }
    }

    public void Dispose()
    {
        KillChild();
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (!Directory.Exists(_folder))
                {
                    return;
                }

                Directory.Delete(_folder, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A file of a process still shutting down is locked: wait a moment and try again, then give up quietly.
                Thread.Sleep(100);
            }
        }
    }

    private List<string[]> ReadRuns()
    {
        var file = InFolder("args.txt");
        if (!File.Exists(file))
        {
            return [];
        }

        return File.ReadAllLines(file)
            .Where(line => line.Length > 0)
            .Select(line => JsonSerializer.Deserialize<string[]>(line) ?? [])
            .ToList();
    }

    private string InFolder(string name) => System.IO.Path.Combine(_folder, name);

    private void KillChild()
    {
        try
        {
            if (ChildProcessId is { } id)
            {
                using var child = Process.GetProcessById(id);
                child.Kill(entireProcessTree: true);
                child.WaitForExit(2000);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            // Already gone, or not ours any more.
        }
    }
}

internal static class FakeFfmpegHarness
{
    /// <summary>The folder the test projects' build puts the helper's output in (<c>$(OutDir)fake-ffmpeg</c>).</summary>
    private static string BuiltHelperFolder => System.IO.Path.Combine(AppContext.BaseDirectory, "fake-ffmpeg");

    /// <summary>
    /// Copies the built helper into a fresh folder (<c>{temp}/Template Name Fake Ffmpeg/{guid}</c>), writes the scenario and the frame
    /// next to it and returns the fake. <paramref name="frame"/> defaults to a small valid PNG.
    /// </summary>
    internal static FakeFfmpeg Create(FakeFfmpegScenario scenario, byte[]? frame = null)
    {
        var source = BuiltHelperFolder;
        if (!Directory.Exists(source))
        {
            throw new DirectoryNotFoundException($"The fake ffmpeg was not built next to the tests: {source} is missing.");
        }

        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Template Name Fake Ffmpeg", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, System.IO.Path.Combine(folder, System.IO.Path.GetFileName(file)));
        }

        File.WriteAllText(System.IO.Path.Combine(folder, "scenario.txt"), scenario.ToString());
        File.WriteAllBytes(System.IO.Path.Combine(folder, "frame.png"), frame ?? ImageFixtures.Png(16, 9));

        var program = System.IO.Path.Combine(folder, OperatingSystem.IsWindows() ? "fake-ffmpeg.exe" : "fake-ffmpeg");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                program,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        }

        return new FakeFfmpeg(folder, program);
    }
}
