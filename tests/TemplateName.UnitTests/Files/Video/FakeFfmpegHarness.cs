using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace TemplateName.UnitTests.Files.Video;

// This file uses the base class library only (no test framework, no image library, no other test file), so another test project can
// link it with a <Compile Include=... Link=...> item as it does the identity provider fake.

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

    /// <summary>
    /// Exits 3 after writing hostile UTF-8 text to standard error: CR, LF, tab, NUL, an escape sequence, DEL, a C1 control, a line
    /// separator (U+2028), a right-to-left override (U+202E) and a line of 5,000 characters, as a crafted video could make ffmpeg echo.
    /// </summary>
    HostileStderr,

    /// <summary>Answers <c>-version</c> with exit code 5 and a message on standard error (a program that is not a working ffmpeg).</summary>
    VersionExitsNonZero,

    /// <summary>Never answers <c>-version</c>: sleeps until it is killed.</summary>
    VersionSleeps,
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
            // The fake writes the file under another name and moves it into place, so a read sees all of it or none; a file that is
            // still locked, or has no number in it, is "not yet" all the same.
            try
            {
                var file = InFolder("child.pid");
                if (!File.Exists(file))
                {
                    return null;
                }

                return int.TryParse(File.ReadAllText(file), CultureInfo.InvariantCulture, out var id) ? id : null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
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

                // The id may have been given to another program since: only a copy of the fake is killed.
                if (child.ProcessName.StartsWith("fake-ffmpeg", StringComparison.OrdinalIgnoreCase))
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit(2000);
                }
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException
            or NotSupportedException or AggregateException or System.ComponentModel.Win32Exception)
        {
            // Already gone, not ours any more, or not killable: Dispose never throws.
        }
    }
}

internal static class FakeFfmpegHarness
{
    /// <summary>The folder the test projects' build puts the helper's output in (<c>$(OutDir)fake-ffmpeg-files</c>).</summary>
    private static string BuiltHelperFolder => System.IO.Path.Combine(AppContext.BaseDirectory, "fake-ffmpeg-files");

    /// <summary>A minimal valid PNG: 1x1 pixel, 8-bit RGB (one red pixel), one IDAT chunk. Hard-coded so the harness needs no image library.</summary>
    private static readonly byte[] DefaultFrame =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x02, 0x00, 0x00, 0x00,
        0x90, 0x77, 0x53, 0xDE,
        0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41, 0x54, 0x78, 0x9C, 0x63, 0xF8, 0xCF, 0xC0, 0x00, 0x00, 0x03, 0x01, 0x01, 0x00,
        0xC9, 0xFE, 0x92, 0xEF,
        0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
    ];

    /// <summary>
    /// Copies the built helper into a fresh folder (<c>{temp}/Template Name Fake Ffmpeg/{guid}</c>), writes the scenario and the frame
    /// next to it and returns the fake. <paramref name="frame"/> defaults to a minimal valid PNG.
    /// </summary>
    /// <remarks>
    /// The program is an apphost, so it must find a .NET runtime without environment variables when the caller clears the environment
    /// (the Windows registry, or on Linux a global install: /usr/share/dotnet, /usr/lib/dotnet or /etc/dotnet/install_location). If a
    /// test that clears the environment cannot start the fake, look there first when triaging a CI failure.
    /// </remarks>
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
        File.WriteAllBytes(System.IO.Path.Combine(folder, "frame.png"), frame ?? DefaultFrame);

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
