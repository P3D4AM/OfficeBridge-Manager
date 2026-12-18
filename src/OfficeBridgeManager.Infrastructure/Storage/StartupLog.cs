using System.Diagnostics;
using System.Text;

namespace OfficeBridgeManager.Infrastructure.Storage;

/// <summary>
/// Bootstrap-grade startup diagnostics: plain-text, dependency-free logging that
/// works even when Serilog is not configured yet or the DI container failed to
/// build. Every entry carries a timestamp, an explicit startup stage, the full
/// exception chain (type, message, stack trace, inner exceptions) and never any
/// secret, settings value or remote credential.
///
/// Location: <c>%LOCALAPPDATA%\OfficeBridgeManager\Logs</c> — writable by the
/// interactive user, independent of the installation directory and of the
/// machine-wide ProgramData ACLs.
/// </summary>
public static class StartupLog
{
    private static readonly object Gate = new();
    private static string? _directoryOverride;
    private static string? _runLogPath;

    /// <summary>Directory the startup diagnostics are written to.</summary>
    public static string LogsDirectory => _directoryOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OfficeBridgeManager",
        "Logs");

    /// <summary>Log file of the current run (null before <see cref="StartRun"/>).</summary>
    public static string? RunLogPath => _runLogPath;

    /// <summary>Test seam: redirects the log directory (null restores the default).</summary>
    public static void UseDirectory(string? directory)
    {
        lock (Gate)
        {
            _directoryOverride = directory;
            _runLogPath = null;
        }
    }

    /// <summary>
    /// Starts a run-scoped log file with an environment header. Safe to call
    /// before anything else in the process is initialized.
    /// </summary>
    public static void StartRun(string productVersion)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(LogsDirectory);
                _runLogPath = Path.Combine(LogsDirectory, $"startup-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
                var header = new StringBuilder()
                    .AppendLine("==================================================")
                    .AppendLine($"Run started : {Now()}")
                    .AppendLine($"Version     : {productVersion}")
                    .AppendLine($"Process     : PID {Environment.ProcessId}, 64-bit: {Environment.Is64BitProcess}")
                    .AppendLine($"OS          : {Environment.OSVersion.VersionString}")
                    .AppendLine($".NET        : {Environment.Version}")
                    .AppendLine($"Elevated    : {IsElevated()}")
                    .AppendLine($"Culture     : {System.Globalization.CultureInfo.CurrentCulture.Name}")
                    .AppendLine("==================================================")
                    .ToString();
                File.AppendAllText(_runLogPath, header);
                PruneOldLogs();
            }
            catch
            {
                // Diagnostics must never crash the application.
            }
        }
    }

    /// <summary>Writes a plain informational entry (e.g. the final STARTUP COMPLETE marker).</summary>
    public static void Info(string message) => Write("INFO    ", message);

    /// <summary>
    /// Writes the full diagnostic of an exception: current stage, exception
    /// type, message, stack trace and the complete inner-exception chain.
    /// </summary>
    public static void Exception(Exception? exception, string? stage = null, bool fatal = false)
    {
        if (exception is null)
        {
            return;
        }

        var sb = new StringBuilder();
        sb.Append("Stage: ").AppendLine(string.IsNullOrEmpty(stage) ? "(not recorded)" : stage);
        AppendChain(sb, exception);
        Write(fatal ? "FATAL   " : "EXCEPTION", sb.ToString().TrimEnd());
    }

    /// <summary>
    /// Runs <paramref name="action"/> inside a named startup stage. Begin/end
    /// (with elapsed time) are logged, failures are logged with the full
    /// exception chain and rethrown — never swallowed.
    /// </summary>
    public static void RunStage(string name, Action action)
    {
        var sw = Stopwatch.StartNew();
        Write("STAGE-BEGIN", name);
        try
        {
            action();
            sw.Stop();
            Write("STAGE-END", $"{name} (ok, {sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            sw.Stop();
            Write("STAGE-END", $"{name} (FAILED after {sw.ElapsedMilliseconds} ms)");
            Exception(ex, name, fatal: true);
            throw;
        }
    }

    /// <summary>Generic variant of <see cref="RunStage(string, Action)"/>.</summary>
    /// <remarks>
    /// Deliberately NOT delegating to <see cref="RunStage(string, Action)"/>:
    /// the assignment lambda below is convertible to BOTH Action and Func&lt;T&gt;,
    /// so a delegation call would re-resolve to this generic overload and
    /// recurse forever (stack overflow).
    /// </remarks>
    public static T RunStage<T>(string name, Func<T> func)
    {
        var sw = Stopwatch.StartNew();
        Write("STAGE-BEGIN", name);
        try
        {
            var result = func();
            sw.Stop();
            Write("STAGE-END", $"{name} (ok, {sw.ElapsedMilliseconds} ms)");
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();
            Write("STAGE-END", $"{name} (FAILED after {sw.ElapsedMilliseconds} ms)");
            Exception(ex, name, fatal: true);
            throw;
        }
    }

    /// <summary>
    /// Writes a standalone crash report (used for AppDomain-level fatal errors
    /// where the process is about to die and the run log may be lost).
    /// </summary>
    public static void WriteCrashReport(Exception exception, string source, string? stage = null)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(LogsDirectory);
                var path = Path.Combine(LogsDirectory, $"crash-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
                var sb = new StringBuilder()
                    .AppendLine($"CRASH REPORT — {source}")
                    .AppendLine($"Time: {Now()} | PID {Environment.ProcessId} | OS {Environment.OSVersion.VersionString}")
                    .AppendLine($"Stage: {(string.IsNullOrEmpty(stage) ? "(not recorded)" : stage)}");
                AppendChain(sb, exception);
                File.AppendAllText(path, sb.ToString());
                PruneOldLogs();
            }
            catch
            {
                // Diagnostics must never crash the application.
            }
        }
    }

    /// <summary>Keeps the <paramref name="keep"/> newest files (startup + crash logs).</summary>
    public static void PruneOldLogs(int keep = 10)
    {
        try
        {
            var directory = new DirectoryInfo(LogsDirectory);
            if (!directory.Exists)
            {
                return;
            }

            foreach (var victim in directory
                .EnumerateFiles("*.log")
                .OrderByDescending(f => f.CreationTimeUtc)
                .Skip(keep))
            {
                victim.Delete();
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private static void Write(string level, string message)
    {
        lock (Gate)
        {
            try
            {
                if (_runLogPath is null)
                {
                    Directory.CreateDirectory(LogsDirectory);
                    _runLogPath = Path.Combine(LogsDirectory, $"startup-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
                }

                File.AppendAllText(_runLogPath, $"[{Now()}] [{level.TrimEnd()}] {message}{Environment.NewLine}");
            }
            catch
            {
                // Diagnostics must never crash the application.
            }
        }
    }

    private static void AppendChain(StringBuilder sb, Exception exception)
    {
        var depth = 0;
        var current = exception;
        while (current is not null)
        {
            sb.AppendLine($"  [{depth}] Type    : {current.GetType().FullName}");
            sb.AppendLine($"      Message : {current.Message}");
            if (current.StackTrace is not null)
            {
                foreach (var frame in current.StackTrace.Split(Environment.NewLine))
                {
                    var trimmed = frame.Trim();
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }

                    sb.AppendLine("      " + trimmed);
                }
            }
            else
            {
                sb.AppendLine("      StackTrace: (not captured)");
            }

            if (current is AggregateException aggregate && aggregate.InnerExceptions.Count > 1)
            {
                foreach (var inner in aggregate.InnerExceptions.Skip(1))
                {
                    sb.AppendLine("      --- additional aggregate exception ---");
                    AppendChain(sb, inner);
                }
            }

            current = current.InnerException;
            depth++;
        }
    }

    private static string Now() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);

    private static string IsElevated()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return "n/a (non-Windows)";
            }

            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator).ToString();
        }
        catch
        {
            return "unknown";
        }
    }
}
