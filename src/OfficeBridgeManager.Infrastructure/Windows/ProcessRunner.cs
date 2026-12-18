using System.ComponentModel;
using System.Diagnostics;
using OfficeBridgeManager.Core.Abstractions;

namespace OfficeBridgeManager.Infrastructure.Windows;

/// <summary>
/// AUDIT FIX D (v0.2.0): runs an external process with a REAL timeout.
/// The v0.1.0 code read STDOUT synchronously BEFORE applying the timeout —
/// a process that never closed its pipes could block the read forever and
/// the 15-second timeout could never fire.
///
/// This runner:
///   - reads STDOUT/STDERR asynchronously and concurrently,
///   - enforces the timeout through a linked CancellationTokenSource,
///   - kills the ENTIRE process tree when the timeout (or cancellation) fires,
///   - reaps the process before returning, and
///   - releases every stream/handle on all paths.
/// </summary>
internal static class ProcessRunner
{
    /// <summary>Exit-code + captured output of a completed (or timed-out) process.</summary>
    public sealed record Outcome(int ExitCode, string Output, string Error, bool TimedOut)
    {
        public static Outcome Completed(int exitCode, string output, string error)
            => new(exitCode, output, error, TimedOut: false);

        public static Outcome TimedOutAt(string output, string error)
            => new(-1, output, error, TimedOut: true);
    }

    public static async Task<Outcome> RunAsync(
        ProcessStartInfo start,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(start);

        using var process = Process.Start(start);
        if (process is null)
        {
            return new Outcome(-1, string.Empty, "فرایند راه‌اندازی نشد.", TimedOut: false);
        }

        // Read both pipes concurrently; nothing is read synchronously.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        // RACE the exit against the timeout. WaitForExitAsync(token) alone
        // cannot be trusted to honour the token on every platform (observed
        // on .NET 10 Linux: the cancellation surfaces only at process exit),
        // so the timeout is enforced by an independent delay task.
        var exitTask = process.WaitForExitAsync(CancellationToken.None);
        var timeoutTask = Task.Delay(timeout, ct);

        var finished = await Task.WhenAny(exitTask, timeoutTask).ConfigureAwait(false);

        if (ReferenceEquals(finished, exitTask))
        {
            // Pipes close when the process exits; both reads finish now.
            var output = await SafeReadAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            return Outcome.Completed(process.ExitCode, output, string.Empty);
        }

        // The timeout (or the caller's cancellation) fired first.
        if (ct.IsCancellationRequested)
        {
            KillTree(process);
            throw new OperationCanceledException(ct);
        }

        KillTree(process);
        var partial = await SafeReadAsync(stdoutTask, stderrTask).ConfigureAwait(false);
        return Outcome.TimedOutAt(partial, $"پردازش پس از {timeout.TotalSeconds:0} ثانیه متوقف (kill) شد.");
    }

    private static async Task<string> SafeReadAsync(Task<string> stdoutTask, Task<string> stderrTask)
    {
        // After the process is gone both pipes reach EOF; tolerate a faulted
        // read so a dead pipe can never fail the harvest.
        var results = await Task.WhenAll(SoftWrap(stdoutTask), SoftWrap(stderrTask)).ConfigureAwait(false);
        return results[0] + results[1];
    }

    private static async Task<string> SoftWrap(Task<string> task)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    /// <summary>Reads the version line of a binary with a bounded lifetime.</summary>
    public static async Task<string> ReadFirstLineAsync(
        string fileName,
        string arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(fileName) ?? Environment.CurrentDirectory,
            };

            var outcome = await RunAsync(start, timeout, ct).ConfigureAwait(false);
            var firstLine = (outcome.Output + outcome.Error).Split('\n', 2)[0].Trim();
            return firstLine.Length > 60 ? firstLine[..60] : firstLine;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or IOException)
        {
            return "unknown";
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Already exited (or access denied) — nothing to kill.
        }

        try
        {
            // Reap asynchronously so handles are released before we return.
            process.WaitForExit(5000);
        }
        catch (InvalidOperationException)
        {
            // Process already gone.
        }
    }

}
