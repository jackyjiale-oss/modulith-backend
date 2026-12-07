using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace TemplateName.Modules.Files.Infrastructure.Video;

/// <summary>How an ffmpeg run ended.</summary>
internal enum FfmpegRunOutcome
{
    /// <summary>The program exited by itself within the limits; see the exit code.</summary>
    Completed,

    /// <summary>The run passed its timeout and the process tree was killed.</summary>
    TimedOut,

    /// <summary>The program wrote more than the output cap and the process tree was killed.</summary>
    OutputTooLarge,
}

/// <summary>
/// One ffmpeg run: the exit code (meaningful for <see cref="FfmpegRunOutcome.Completed"/> only), standard output (at most the cap) and the
/// start of standard error (at most 4 KiB, decoded as UTF-8; raw, so never log or show it without sanitising).
/// </summary>
internal sealed record FfmpegRunResult(int ExitCode, byte[] Output, string ErrorText, FfmpegRunOutcome Outcome);

/// <summary>
/// Runs a program on an untrusted input with hard limits: no shell (<see cref="ProcessStartInfo.ArgumentList"/>), an empty environment,
/// standard input closed at once, a fresh empty working folder, below-normal priority, standard output and standard error read at the same
/// time (so neither pipe can fill and stall the program), standard output capped, standard error capped at 4 KiB, and the whole process
/// tree killed at the timeout, at the output cap or on cancellation, and waited for before this method returns.
/// </summary>
internal static class FfmpegProcess
{
    private const int ErrorCap = 4096;
    private const int ChunkSize = 81920;

    // How long to wait, after a kill or once the output has ended, for the process to exit and the readers to finish.
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Runs <paramref name="executable"/> with <paramref name="arguments"/>. A failure to start the program (missing, not executable) is
    /// thrown as is (<see cref="Win32Exception"/> and the like). Cancellation throws <see cref="OperationCanceledException"/> only after
    /// the process tree is dead.
    /// </summary>
    internal static async Task<FfmpegRunResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        long maxOutputBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        cancellationToken.ThrowIfCancellationRequested();

        // An unpredictable name, created owner-only (0700) on Unix.
        var workingDirectory = Directory.CreateTempSubdirectory("TemplateName.Ffmpeg-").FullName;
        try
        {
            var startInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = workingDirectory,
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            // Nothing is passed on: ffmpeg needs no variable (measured), and the host's (connection strings, secrets) stay out of reach.
            startInfo.Environment.Clear();

            using var process = new Process { StartInfo = startInfo };
            process.Start();
            try
            {
                return await SuperviseAsync(process, timeout, maxOutputBytes, cancellationToken);
            }
            catch
            {
                // Never leave the program running behind an unexpected failure, and let it exit before the process is disposed.
                Kill(process);
                await SettleAsync(process.WaitForExitAsync(CancellationToken.None));
                throw;
            }
        }
        finally
        {
            TryDeleteDirectory(workingDirectory);
        }
    }

    private static async Task<FfmpegRunResult> SuperviseAsync(Process process, TimeSpan timeout, long maxOutputBytes, CancellationToken cancellationToken)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The program already exited and the pipe is broken: nothing to close.
        }

        TryLowerPriority(process);

        // The readers take no token: they end when the pipes close, which a kill of the tree guarantees.
        var outputTask = ReadOutputAsync(process.StandardOutput.BaseStream, maxOutputBytes);
        var errorTask = ReadErrorAsync(process.StandardError.BaseStream);
        var exitTask = process.WaitForExitAsync(CancellationToken.None);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        var outcome = FfmpegRunOutcome.Completed;
        try
        {
            var output = await outputTask.WaitAsync(deadline.Token);
            if (output is null)
            {
                outcome = FfmpegRunOutcome.OutputTooLarge;
                Kill(process);
            }
            else
            {
                await Task.WhenAll(exitTask, errorTask).WaitAsync(deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            outcome = FfmpegRunOutcome.TimedOut;
            Kill(process);
        }

        // Whatever happened, the tree is dead or exited by now; wait (bounded) so no reader or process outlives the call.
        await SettleAsync(Task.WhenAll(exitTask, outputTask, errorTask));
        cancellationToken.ThrowIfCancellationRequested();

        var exitCode = process.HasExited ? process.ExitCode : -1;
        var errorText = errorTask.IsCompletedSuccessfully ? errorTask.Result : string.Empty;
        var bytes = outcome == FfmpegRunOutcome.Completed && outputTask.IsCompletedSuccessfully ? outputTask.Result ?? [] : [];
        return new FfmpegRunResult(exitCode, bytes, errorText, outcome);
    }

    /// <summary>Reads standard output to its end; <see langword="null"/> as soon as it passes <paramref name="maxBytes"/> (reading stops there).</summary>
    private static async Task<byte[]?> ReadOutputAsync(Stream stream, long maxBytes)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[ChunkSize];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // A broken pipe ends the output like its end does; the exit code tells whether the run worked.
        }

        return buffer.ToArray();
    }

    /// <summary>Keeps the first 4 KiB of standard error and drains the rest, so a chatty program never blocks on a full pipe.</summary>
    private static async Task<string> ReadErrorAsync(Stream stream)
    {
        var kept = new byte[ErrorCap];
        var keptLength = 0;
        var chunk = new byte[ChunkSize];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk)) > 0)
            {
                var take = Math.Min(read, ErrorCap - keptLength);
                if (take > 0)
                {
                    Array.Copy(chunk, 0, kept, keptLength, take);
                    keptLength += take;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // A broken pipe: keep what was read.
        }

        return Encoding.UTF8.GetString(kept, 0, keptLength);
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // Already exited, or part of the tree could not be killed; the bounded wait that follows covers both.
        }
    }

    private static void TryLowerPriority(Process process)
    {
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // The process already exited, or the platform refused: the run goes on at normal priority.
        }
    }

    private static async Task SettleAsync(Task task)
    {
        try
        {
            await task.WaitAsync(SettleTimeout);
        }
        catch (TimeoutException)
        {
            // A process that survived the kill keeps a pipe open; the run is over all the same.
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // A pipe broken by the kill.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Left in the temp folder; ffmpeg writes nothing there in a normal run.
        }
    }
}
