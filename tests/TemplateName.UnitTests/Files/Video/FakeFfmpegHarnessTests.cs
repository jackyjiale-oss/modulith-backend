using System.Diagnostics;
using System.Globalization;
using System.Text;
using TemplateName.UnitTests.Files.Processing;

namespace TemplateName.UnitTests.Files.Video;

public sealed class FakeFfmpegHarnessTests
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public async Task Png_scenario_writes_the_frame_to_standard_output()
    {
        var frame = ImageFixtures.Png(32, 18);
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png, frame);

        var run = await RunAsync(fake.Path, ["-i", "input.mp4", "pipe:1"]);

        run.ExitCode.ShouldBe(0);
        run.Output.ShouldBe(frame);
        run.Output.Take(PngSignature.Length).ShouldBe(PngSignature);
    }

    [Fact]
    public async Task The_default_frame_is_a_valid_png()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);

        var run = await RunAsync(fake.Path, ["-i", "input.mp4"]);

        run.ExitCode.ShouldBe(0);
        run.Output.Take(PngSignature.Length).ShouldBe(PngSignature);
        run.Output.Length.ShouldBeGreaterThan(PngSignature.Length);
    }

    [Fact]
    public async Task Arguments_are_recorded_in_order()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);
        string[] first = ["-nostdin", "-ss", "1", "-vf", "scale=w='min(1280,iw)':h='min(1280,ih)'", "-i", "C:\\a folder\\clip 1.mp4", "pipe:1"];
        string[] second = ["-ss", "0", "-i", "other.mp4"];

        fake.Runs.ShouldBe(0);
        await RunAsync(fake.Path, first);
        fake.Runs.ShouldBe(1);
        fake.ReceivedArguments.ShouldBe(first);

        await RunAsync(fake.Path, second);
        fake.Runs.ShouldBe(2);
        fake.ReceivedArguments.ShouldBe(second);
    }

    [Fact]
    public async Task Sleep_scenario_runs_until_it_is_killed()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Sleep);
        using var process = Start(fake.Path);
        try
        {
            process.StandardInput.Close();
            await WaitUntilAsync(() => fake.ChildProcessId is not null);
            await Task.Delay(500, Cancel);

            process.HasExited.ShouldBeFalse();
            var childId = fake.ChildProcessId.ShouldNotBeNull();
            IsRunning(childId).ShouldBeTrue();

            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(Cancel);

            await WaitUntilAsync(() => !IsRunning(childId));
            IsRunning(childId).ShouldBeFalse();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    [Fact]
    public async Task Version_is_answered()
    {
        // The two scenarios that break -version on purpose are the startup check's test material.
        var answering = Enum.GetValues<FakeFfmpegScenario>()
            .Where(scenario => scenario is not (FakeFfmpegScenario.VersionExitsNonZero or FakeFfmpegScenario.VersionSleeps));
        foreach (var scenario in answering)
        {
            using var fake = FakeFfmpegHarness.Create(scenario);

            var run = await RunAsync(fake.Path, ["-version"]);

            run.ExitCode.ShouldBe(0, scenario.ToString());
            Encoding.UTF8.GetString(run.Output).Trim().ShouldBe("ffmpeg version fake", scenario.ToString());
            fake.ReceivedArguments.ShouldBe(["-version"]);
        }
    }

    [Fact]
    public void The_folder_path_contains_a_space()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);

        fake.Path.ShouldContain(" ");
        Path.GetDirectoryName(fake.Path).ShouldNotBeNull().ShouldContain(" ");
        File.Exists(fake.Path).ShouldBeTrue();
    }

    [Fact]
    public async Task Environment_count_and_stdin_state_are_recorded()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);

        await RunAsync(fake.Path, ["-i", "a.mp4"], clearEnvironment: true);
        var baseline = fake.EnvironmentVariableCount;
        fake.StdinWasClosed.ShouldBeTrue();

        await RunAsync(fake.Path, ["-i", "a.mp4"], clearEnvironment: true, extraEnvironment: ("FAKE_FFMPEG_PROBE", "1"));
        fake.EnvironmentVariableCount.ShouldBe(baseline + 1);

        await RunAsync(fake.Path, ["-i", "a.mp4"], closeStdin: false);
        fake.StdinWasClosed.ShouldBeFalse();
    }

    [Fact]
    public async Task Junk_and_empty_and_nonzero_scenarios_behave_as_specified()
    {
        using var junk = FakeFfmpegHarness.Create(FakeFfmpegScenario.Junk);
        var junkRun = await RunAsync(junk.Path, ["-i", "a.mp4"]);
        junkRun.ExitCode.ShouldBe(0);
        junkRun.Output.Length.ShouldBe(200);
        junkRun.Output.Take(PngSignature.Length).ShouldNotBe(PngSignature);

        using var empty = FakeFfmpegHarness.Create(FakeFfmpegScenario.Empty);
        var emptyRun = await RunAsync(empty.Path, ["-i", "a.mp4"]);
        emptyRun.ExitCode.ShouldBe(0);
        emptyRun.Output.ShouldBeEmpty();

        using var failing = FakeFfmpegHarness.Create(FakeFfmpegScenario.ExitNonZero);
        var failingRun = await RunAsync(failing.Path, ["-i", "a.mp4"]);
        failingRun.ExitCode.ShouldBe(3);
        failingRun.Output.ShouldBeEmpty();
        failingRun.Error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task HostileStderr_writes_control_characters_and_a_long_line_then_exits_non_zero()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.HostileStderr);

        var run = await RunAsync(fake.Path, ["-i", "a.mp4"]);

        run.ExitCode.ShouldBe(3);
        run.Output.ShouldBeEmpty();
        run.Error.ShouldContain("\r\nForged: entry\n");
        run.Error.ShouldContain('\0');
        run.Error.ShouldContain('\u001b');
        run.Error.Length.ShouldBeGreaterThan(5000);
    }

    [Fact]
    public async Task EmptyUnlessOffsetZero_answers_by_offset()
    {
        var frame = ImageFixtures.Png(16, 9);
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.EmptyUnlessOffsetZero, frame);

        var late = await RunAsync(fake.Path, ["-ss", "1", "-i", "a.mp4"]);
        late.ExitCode.ShouldBe(0);
        late.Output.ShouldBeEmpty();

        foreach (var zero in new[] { "0", "0.0", "0.000", "00:00:00" })
        {
            var run = await RunAsync(fake.Path, ["-ss", zero, "-i", "a.mp4"]);
            run.ExitCode.ShouldBe(0, zero);
            run.Output.ShouldBe(frame, zero);
        }

        var fractional = await RunAsync(fake.Path, ["-ss", 0.5.ToString(CultureInfo.InvariantCulture), "-i", "a.mp4"]);
        fractional.Output.ShouldBeEmpty();
    }

    [Fact]
    public async Task ChattyStderrThenPng_writes_a_mebibyte_to_standard_error_then_the_frame()
    {
        var frame = ImageFixtures.Png(16, 9);
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.ChattyStderrThenPng, frame);

        var run = await RunAsync(fake.Path, ["-i", "a.mp4"]);

        run.ExitCode.ShouldBe(0);
        run.Error.Length.ShouldBeGreaterThanOrEqualTo(1024 * 1024);
        run.Output.ShouldBe(frame);
    }

    [Fact]
    public async Task HugeOutput_writes_at_least_sixty_four_mebibytes_starting_with_the_png_signature()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.HugeOutput);
        using var process = Start(fake.Path);
        process.StandardInput.Close();
        var errorTask = process.StandardError.ReadToEndAsync(Cancel);

        var stream = process.StandardOutput.BaseStream;
        var signature = new byte[PngSignature.Length];
        await stream.ReadExactlyAsync(signature, Cancel);
        long total = signature.Length;
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, Cancel)) > 0)
        {
            total += read;
        }

        await process.WaitForExitAsync(Cancel);
        await errorTask;
        signature.ShouldBe(PngSignature);
        total.ShouldBeGreaterThanOrEqualTo(64L * 1024 * 1024);
    }

    [Fact]
    public void Dispose_removes_the_folder()
    {
        var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);
        var folder = Path.GetDirectoryName(fake.Path)!;
        Directory.Exists(folder).ShouldBeTrue();

        fake.Dispose();

        Directory.Exists(folder).ShouldBeFalse();
        Should.NotThrow(fake.Dispose);
    }

    [Fact]
    public void Default_frame_is_a_valid_png()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);
        var png = File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(fake.Path)!, "frame.png"));

        png.Take(PngSignature.Length).ShouldBe(PngSignature);
        // Walk the chunks by structure (length, type, data, CRC) with no image library: IHDR first, IDAT inflating to whole rows, IEND last.
        var offset = PngSignature.Length;
        var types = new List<string>();
        var width = 0;
        var height = 0;
        var colorType = 0;
        using var imageData = new MemoryStream();
        while (offset < png.Length)
        {
            var length = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4));
            var type = Encoding.ASCII.GetString(png, offset + 4, 4);
            var data = png.AsSpan(offset + 8, length);
            var crc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset + 8 + length, 4));
            Crc32(png.AsSpan(offset + 4, 4 + length)).ShouldBe(crc, type);
            types.Add(type);
            if (type == "IHDR")
            {
                width = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
                height = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
                data[8].ShouldBe((byte)8);
                colorType = data[9];
            }
            else if (type == "IDAT")
            {
                imageData.Write(data);
            }

            offset += 12 + length;
        }

        offset.ShouldBe(png.Length);
        types.First().ShouldBe("IHDR");
        types.ShouldContain("IDAT");
        types.Last().ShouldBe("IEND");
        width.ShouldBeGreaterThan(0);
        height.ShouldBeGreaterThan(0);
        var bytesPerPixel = colorType == 2 ? 3 : 4;
        imageData.Position = 0;
        using var raw = new MemoryStream();
        using (var inflate = new System.IO.Compression.ZLibStream(imageData, System.IO.Compression.CompressionMode.Decompress))
        {
            inflate.CopyTo(raw);
        }

        raw.Length.ShouldBe(height * (1 + (width * bytesPerPixel)));
    }

    [Fact]
    public void ChildProcessId_is_null_while_the_file_is_locked_or_unparsable()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Sleep);
        var file = Path.Combine(Path.GetDirectoryName(fake.Path)!, "child.pid");

        using (new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fake.ChildProcessId.ShouldBeNull();
        }

        File.WriteAllText(file, "not a number");
        fake.ChildProcessId.ShouldBeNull();
        File.WriteAllText(file, string.Empty);
        fake.ChildProcessId.ShouldBeNull();
        File.WriteAllText(file, "1234");
        fake.ChildProcessId.ShouldBe(1234);
    }

    [Fact]
    public async Task ChildProcessId_never_throws_while_the_sleep_scenario_starts()
    {
        using var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Sleep);
        using var process = Start(fake.Path);
        try
        {
            process.StandardInput.Close();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            var reads = 0;
            while (DateTime.UtcNow < deadline)
            {
                reads++;
                if (fake.ChildProcessId is not null)
                {
                    break;
                }
            }

            fake.ChildProcessId.ShouldNotBeNull();
            reads.ShouldBeGreaterThan(0);
            await Task.Delay(100, Cancel);
        }
        finally
        {
            process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task Dispose_does_not_throw_when_the_child_is_already_gone()
    {
        var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Sleep);
        using var process = Start(fake.Path);
        try
        {
            process.StandardInput.Close();
            await WaitUntilAsync(() => fake.ChildProcessId is not null);
            var childId = fake.ChildProcessId.ShouldNotBeNull();
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(Cancel);
            await WaitUntilAsync(() => !IsRunning(childId));

            Should.NotThrow(fake.Dispose);
            Directory.Exists(Path.GetDirectoryName(fake.Path)!).ShouldBeFalse();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            fake.Dispose();
        }
    }

    [Fact]
    public async Task Dispose_does_not_kill_a_process_that_is_not_the_fake()
    {
        // A recycled process id must not cost an unrelated process its life: a copy of the program under another name stands in for it.
        var fake = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);
        using var host = FakeFfmpegHarness.Create(FakeFfmpegScenario.Png);
        var hostFolder = Path.GetDirectoryName(host.Path)!;
        var bystanderPath = Path.Combine(hostFolder, OperatingSystem.IsWindows() ? "bystander.exe" : "bystander");
        File.Copy(host.Path, bystanderPath);
        using var bystander = Start(bystanderPath, ["--fake-ffmpeg-sleeper"]);
        try
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(fake.Path)!, "child.pid"), bystander.Id.ToString(CultureInfo.InvariantCulture));

            fake.Dispose();
            await Task.Delay(500, Cancel);

            bystander.HasExited.ShouldBeFalse();
        }
        finally
        {
            bystander.Kill(entireProcessTree: true);
            await bystander.WaitForExitAsync(Cancel);
            fake.Dispose();
        }
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(15))
            {
                throw new TimeoutException("The condition did not become true in 15 seconds.");
            }

            await Task.Delay(50, Cancel);
        }
    }

    private static Process Start(
        string path,
        string[]? arguments = null,
        bool clearEnvironment = false,
        (string Name, string Value)? extraEnvironment = null)
    {
        var startInfo = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments ?? [])
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (clearEnvironment)
        {
            startInfo.Environment.Clear();
        }

        if (extraEnvironment is { } extra)
        {
            startInfo.Environment[extra.Name] = extra.Value;
        }

        return Process.Start(startInfo) ?? throw new InvalidOperationException("The fake did not start.");
    }

    private static async Task<RunResult> RunAsync(
        string path,
        string[] arguments,
        bool clearEnvironment = false,
        bool closeStdin = true,
        (string Name, string Value)? extraEnvironment = null)
    {
        using var process = Start(path, arguments, clearEnvironment, extraEnvironment);
        if (closeStdin)
        {
            process.StandardInput.Close();
        }

        using var output = new MemoryStream();
        var outputTask = process.StandardOutput.BaseStream.CopyToAsync(output, Cancel);
        var errorTask = process.StandardError.ReadToEndAsync(Cancel);
        await Task.WhenAll(outputTask, errorTask);
        await process.WaitForExitAsync(Cancel);
        process.StandardInput.Close();
        return new RunResult(process.ExitCode, output.ToArray(), await errorTask);
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }

    private sealed record RunResult(int ExitCode, byte[] Output, string Error);
}
