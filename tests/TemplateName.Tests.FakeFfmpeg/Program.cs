// A stand-in for ffmpeg. The scenario (scenario.txt) and the frame (frame.png) are read from the folder this program runs from;
// what a run saw is written there too (args.txt, env.txt, stdin.txt, child.pid) for the test to read. `-version` is answered in
// every scenario, as the real ffmpeg answers it, except the two that exist to break it (VersionExitsNonZero, VersionSleeps).
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

const string SleeperFlag = "--fake-ffmpeg-sleeper";

if (args is [SleeperFlag])
{
    // The grandchild of the Sleep scenario: a process the test can look for after it kills the tree.
    Thread.Sleep(TimeSpan.FromMinutes(10));
    return 0;
}

var folder = AppContext.BaseDirectory;
byte[] pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

File.AppendAllText(Path.Combine(folder, "args.txt"), JsonSerializer.Serialize(args) + "\n");
File.WriteAllText(
    Path.Combine(folder, "env.txt"),
    Environment.GetEnvironmentVariables().Count.ToString(CultureInfo.InvariantCulture));
File.WriteAllText(Path.Combine(folder, "stdin.txt"), StandardInputIsClosed() ? "closed" : "open");

var scenarioFile = Path.Combine(folder, "scenario.txt");
var scenario = File.Exists(scenarioFile) ? File.ReadAllText(scenarioFile).Trim() : string.Empty;

if (args is ["-version"])
{
    switch (scenario)
    {
        case "VersionExitsNonZero":
            Console.Error.WriteLine("fake-ffmpeg: simulated broken program");
            return 5;

        case "VersionSleeps":
            Thread.Sleep(TimeSpan.FromHours(1));
            return 0;

        default:
            WriteOutput("ffmpeg version fake\n"u8);
            return 0;
    }
}

switch (scenario)
{
    case "Png":
        WriteOutput(Frame());
        return 0;

    case "Sleep":
        using (var sleeper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            ArgumentList = { SleeperFlag },
        }))
        {
            // Written under another name and moved into place, so a test polling for child.pid never reads half of it.
            var pending = Path.Combine(folder, "child.pid.tmp");
            File.WriteAllText(pending, sleeper!.Id.ToString(CultureInfo.InvariantCulture));
            File.Move(pending, Path.Combine(folder, "child.pid"), overwrite: true);
            Thread.Sleep(TimeSpan.FromHours(1));
        }

        return 0;

    case "ExitNonZero":
        Console.Error.WriteLine("fake-ffmpeg: simulated failure");
        return 3;

    case "HugeOutput":
        WriteHugeOutput();
        return 0;

    case "Junk":
        var junk = new byte[200];
        Array.Fill(junk, (byte)'J');
        WriteOutput(junk);
        return 0;

    case "Empty":
        return 0;

    case "EmptyUnlessOffsetZero":
        if (OffsetIsZero())
        {
            WriteOutput(Frame());
        }

        return 0;

    case "ChattyStderrThenPng":
        // Only a caller that drains standard error while it reads standard output gets past this.
        using (var error = Console.OpenStandardError())
        {
            var chunk = new byte[1024];
            Array.Fill(chunk, (byte)'e');
            for (var i = 0; i < 1024; i++)
            {
                error.Write(chunk);
            }
        }

        WriteOutput(Frame());
        return 0;

    case "HostileStderr":
        // Raw UTF-8, as ffmpeg writes it, so the non-ASCII characters (NEL, LINE SEPARATOR, RIGHT-TO-LEFT OVERRIDE) survive whatever the
        // console code page is.
        using (var error = Console.OpenStandardError())
        {
            error.Write(System.Text.Encoding.UTF8.GetBytes(
                "first line\r\nForged: entry\n\tafter a tab\0after a nul\u001b[31mred\u007fdel\u0085next\u2028line sep\u202Eflipped "
                + new string('x', 5000)));
            error.Flush();
        }

        return 3;

    default:
        Console.Error.WriteLine($"fake-ffmpeg: unknown scenario '{scenario}'");
        return 64;
}

byte[] Frame() => File.ReadAllBytes(Path.Combine(folder, "frame.png"));

void WriteOutput(ReadOnlySpan<byte> bytes)
{
    using var output = Console.OpenStandardOutput();
    output.Write(bytes);
    output.Flush();
}

void WriteHugeOutput()
{
    const long Total = 80L * 1024 * 1024;
    var chunk = new byte[64 * 1024];
    try
    {
        using var output = Console.OpenStandardOutput();
        output.Write(pngSignature);
        for (long written = pngSignature.Length; written < Total; written += chunk.Length)
        {
            output.Write(chunk);
        }

        output.Flush();
    }
    catch (IOException)
    {
        // The reader gave up (the cap was reached and the process was killed): nothing left to write to.
    }
}

// True when the argument after -ss is zero as a number of seconds (0, 0.0, 0.000) or as a time (00:00:00); no -ss is zero too.
bool OffsetIsZero()
{
    var index = Array.IndexOf(args, "-ss");
    if (index < 0 || index + 1 >= args.Length)
    {
        return true;
    }

    var text = args[index + 1];
    if (text.Contains(':', StringComparison.Ordinal))
    {
        return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var time) && time == TimeSpan.Zero;
    }

    return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds == 0;
}

// Whether standard input ends at once (the caller closed it, or has none). An open pipe nobody writes to is given two seconds,
// so a caller that left it open gets a recorded answer instead of a hang.
bool StandardInputIsClosed()
{
    try
    {
        var read = Console.OpenStandardInput().ReadAsync(new byte[1]).AsTask();
        return read.Wait(TimeSpan.FromSeconds(2)) && read.Result == 0;
    }
    catch (Exception exception) when (exception is IOException or AggregateException)
    {
        return true;
    }
}
