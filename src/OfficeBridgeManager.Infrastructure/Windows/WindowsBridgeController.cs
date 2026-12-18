using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;
using Serilog;

namespace OfficeBridgeManager.Infrastructure.Windows;

/// <summary>
/// Windows bridge: copies the v2rayN Xray binary into ProgramData (source is
/// never modified), installs/validates the dedicated config, registers the
/// boot scheduled task and manages the process — matching ONLY processes
/// whose command line points at office-bridge.json.
/// </summary>
public sealed class WindowsBridgeController : IBridgeDeploymentService
{
    private static readonly string[] CandidatePaths =
    {
        // Configured path is checked first (added at runtime).
        @"C:\Program Files\v2rayN Desktop\bin\xray\xray.exe",
        @"C:\Program Files\v2rayN\bin\xray\xray.exe",
        @"C:\Program Files\v2rayN\xray\xray.exe",
        @"C:\Program Files (x86)\v2rayN\bin\xray\xray.exe",
    };

    private readonly IPathProvider _paths;
    private readonly IXrayConfigService _configs;
    private readonly ISettingsService _settings;
    private readonly ITaskSchedulerService _scheduler;

    public WindowsBridgeController(
        IPathProvider paths,
        IXrayConfigService configs,
        ISettingsService settings,
        ITaskSchedulerService scheduler)
    {
        _paths = paths;
        _configs = configs;
        _settings = settings;
        _scheduler = scheduler;
    }

    public Task<XrayBinaryInfo> LocateWindowsXrayAsync(CancellationToken ct)
    {
        var candidates = new List<string> { _settings.Current.Bridge.V2RayNXrayPath };
        candidates.AddRange(CandidatePaths);
        candidates.Add(_paths.BridgeXrayPath); // Our own copy — last resort on redeploy.

        foreach (var candidate in candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            var version = ReadVersion(candidate);
            return Task.FromResult(new XrayBinaryInfo(
                candidate,
                true,
                version,
                Sha256File(candidate),
                new FileInfo(candidate).Length));
        }

        return Task.FromResult(new XrayBinaryInfo(
            _settings.Current.Bridge.V2RayNXrayPath,
            false,
            null,
            null,
            0));
    }

    public async Task<XrayBinaryInfo> PrepareLocalXrayAsync(CancellationToken ct)
    {
        var source = await LocateWindowsXrayAsync(ct).ConfigureAwait(false);
        if (!source.Exists)
        {
            throw new FileNotFoundException(
                "فایل xray.exe (V2RayN) یافت نشد؛ V2RayN را نصب کنید یا مسیر را در تنظیمات اصلاح کنید.",
                source.Path);
        }

        // Never copy our copy onto itself.
        if (!string.Equals(source.Path, _paths.BridgeXrayPath, StringComparison.OrdinalIgnoreCase))
        {
            _paths.EnsureDirectories();
            var existingHash = File.Exists(_paths.BridgeXrayPath) ? Sha256File(_paths.BridgeXrayPath) : null;
            if (!string.Equals(existingHash, source.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(source.Path, _paths.BridgeXrayPath, overwrite: true);
                Log.Information("Xray binary copied to {Destination} (SHA256 {Hash})", _paths.BridgeXrayPath, source.Sha256);
            }
        }

        return new XrayBinaryInfo(
            _paths.BridgeXrayPath,
            File.Exists(_paths.BridgeXrayPath),
            source.Version,
            Sha256File(_paths.BridgeXrayPath),
            new FileInfo(_paths.BridgeXrayPath).Length);
    }

    public async Task<BridgeInstallResult> InstallBridgeAsync(DeploymentContext ctx, CancellationToken ct)
    {
        ctx.BridgeConfigJson ??= _configs.GenerateBridgeConfig(ctx.Settings, ctx.ProfileUuid);
        ctx.BridgeTaskXml ??= _configs.GenerateBridgeTaskXml(
            _paths.BridgeXrayPath, _paths.BridgeConfigPath, _paths.ProgramDataDir);

        var log = new List<string>();
        var previousConfig = File.Exists(_paths.BridgeConfigPath)
            ? await File.ReadAllTextAsync(_paths.BridgeConfigPath, ct).ConfigureAwait(false)
            : null;
        var taskExisted = await _scheduler.IsTaskRegisteredAsync(ct).ConfigureAwait(false);
        var wasRunning = (await GetBridgeStatusAsync(ct).ConfigureAwait(false)).State == ServiceState.Running;

        try
        {
            var binary = await PrepareLocalXrayAsync(ct).ConfigureAwait(false);
            log.Add("باینری Xray آماده شد (نسخه " + binary.Version + ").");

            // Stop the previous bridge process before swapping the config.
            await StopOurProcessesAsync(ct).ConfigureAwait(false);

            _paths.EnsureDirectories();
            await File.WriteAllTextAsync(_paths.BridgeConfigPath, ctx.BridgeConfigJson, ct).ConfigureAwait(false);
            log.Add("کانفیگ Bridge نوشته شد.");

            var validation = await ValidateLocalConfigAsync(_paths.BridgeConfigPath, ct).ConfigureAwait(false);
            if (!validation.IsValid)
            {
                throw new InvalidOperationException("کانفیگ Bridge با xray run -test رد شد: " + validation.Output);
            }

            log.Add("کانفیگ Bridge اعتبارسنجی شد.");

            // AUDIT FIX A (v0.2.0): the registration result is checked. A
            // rejected Task Scheduler registration must FAIL the install (and
            // roll back) instead of being silently reported as success.
            var taskRegistered = await _scheduler.EnsureBridgeTaskAsync(ctx.BridgeTaskXml, ct).ConfigureAwait(false);
            if (!taskRegistered)
            {
                var taskInfo = await _scheduler.GetTaskInfoAsync(ct).ConfigureAwait(false);
                throw new InvalidOperationException(
                    "ثبت Task Scheduler «OfficeBridge» رد شد؛ نصب به‌عنوان ناموفق اعلام و بازگردانی می‌شود."
                    + (string.IsNullOrWhiteSpace(taskInfo) ? string.Empty : Environment.NewLine + taskInfo));
            }

            log.Add("Task Scheduler با موفقیت ثبت شد.");

            var pid = StartBridgeProcess();
            await Task.Delay(1500, ct).ConfigureAwait(false);
            if (!IsPidAlive(pid))
            {
                throw new InvalidOperationException(
                    "پردازش Bridge بلافاصله متوقف شد — آخرین خطاهای فایل لاگ را در صفحه سرویس‌ها ببینید (PID " + pid + ").");
            }

            log.Add($"پردازش Bridge با PID {pid} در حال اجراست.");
            return new BridgeInstallResult(true, null, string.Join(Environment.NewLine, log), false, null);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Bridge installation failed; rolling back");
            var rollbackReport = await RollbackInternalAsync(previousConfig, taskExisted, wasRunning, ct).ConfigureAwait(false);
            return new BridgeInstallResult(false, ex.Message, string.Join(Environment.NewLine, log), true, rollbackReport);
        }
    }

    public async Task<ServiceSnapshot> GetBridgeStatusAsync(CancellationToken ct)
    {
        var pids = await FindOurProcessIdsAsync(ct).ConfigureAwait(false);
        var taskRegistered = await _scheduler.IsTaskRegisteredAsync(ct).ConfigureAwait(false);
        var taskInfo = await _scheduler.GetTaskInfoAsync(ct).ConfigureAwait(false);

        ServiceState state;
        if (pids.Count > 0)
        {
            state = ServiceState.Running;
        }
        else if (taskRegistered)
        {
            state = ServiceState.Stopped;
        }
        else
        {
            state = ServiceState.NotInstalled;
        }

        var errorLog = ReadLogTail(_paths.XrayErrorLogPath, 40);

        return new ServiceSnapshot
        {
            Kind = ManagedServiceKind.Bridge,
            State = state,
            Enabled = taskRegistered,
            Pid = pids.FirstOrDefault(),
            Description = "پردازش Xray Bridge روی ویندوز (مستقل از V2RayN)",
            StatusText = taskInfo,
            RecentLog = errorLog,
        };
    }

    public async Task<ServiceControlResult> ControlBridgeAsync(ServiceAction action, CancellationToken ct)
    {
        try
        {
            switch (action)
            {
                case ServiceAction.Start:
                {
                    var pids = await FindOurProcessIdsAsync(ct).ConfigureAwait(false);
                    if (pids.Count > 0)
                    {
                        return new ServiceControlResult
                        {
                            Action = action,
                            Kind = ManagedServiceKind.Bridge,
                            Success = true,
                            Message = "Bridge از قبل در حال اجراست (PID " + pids.First() + ").",
                        };
                    }

                    var pid = StartBridgeProcess();
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    return new ServiceControlResult
                    {
                        Action = action,
                        Kind = ManagedServiceKind.Bridge,
                        Success = IsPidAlive(pid),
                        Message = IsPidAlive(pid)
                            ? $"Bridge راه‌اندازی شد (PID {pid})."
                            : "پردازش Bridge بلافاصله متوقف شد؛ لاگ خطا را بررسی کنید.",
                    };
                }

                case ServiceAction.Stop:
                {
                    var stopped = await StopOurProcessesAsync(ct).ConfigureAwait(false);
                    return new ServiceControlResult
                    {
                        Action = action,
                        Kind = ManagedServiceKind.Bridge,
                        Success = true,
                        Message = stopped == 0 ? "پردازش Bridge در حال اجرا نبود." : $"{stopped} پردازش Bridge متوقف شد.",
                    };
                }

                case ServiceAction.Restart:
                {
                    await StopOurProcessesAsync(ct).ConfigureAwait(false);
                    var pid = StartBridgeProcess();
                    await Task.Delay(1200, ct).ConfigureAwait(false);
                    return new ServiceControlResult
                    {
                        Action = action,
                        Kind = ManagedServiceKind.Bridge,
                        Success = IsPidAlive(pid),
                        Message = IsPidAlive(pid)
                            ? $"Bridge راه‌اندازی مجدد شد (PID {pid})."
                            : "راه‌اندازی مجدد ناموفق بود؛ لاگ خطا را بررسی کنید.",
                    };
                }

                case ServiceAction.Enable:
                    return await _scheduler.ChangeTaskStateAsync(enabled: true, ct).ConfigureAwait(false)
                        ? new ServiceControlResult { Action = action, Kind = ManagedServiceKind.Bridge, Success = true, Message = "Task Bridge فعال شد (اجرا در StartUp)." }
                        : new ServiceControlResult { Action = action, Kind = ManagedServiceKind.Bridge, Success = false, Message = "فعال‌سازی Task ناموفق بود." };

                case ServiceAction.Disable:
                    return await _scheduler.ChangeTaskStateAsync(enabled: false, ct).ConfigureAwait(false)
                        ? new ServiceControlResult { Action = action, Kind = ManagedServiceKind.Bridge, Success = true, Message = "Task Bridge غیرفعال شد (اجرا در StartUp لغو شد)." }
                        : new ServiceControlResult { Action = action, Kind = ManagedServiceKind.Bridge, Success = false, Message = "غیرفعال‌سازی Task ناموفق بود." };

                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
        }
        catch (Exception ex)
        {
            return new ServiceControlResult
            {
                Action = action,
                Kind = ManagedServiceKind.Bridge,
                Success = false,
                Message = ex.Message,
                Detail = ex.ToString(),
            };
        }
    }

    public async Task<ValidationOutcome> ValidateLocalConfigAsync(string localConfigPath, CancellationToken ct)
    {
        // Test seam: replaces the local xray execution (not available in
        // cross-platform unit tests — the process TIMEOUT path itself is
        // covered by ProcessRunnerTests with real processes).
        if (ValidationOverride is not null)
        {
            return await ValidationOverride(localConfigPath, ct).ConfigureAwait(false);
        }

        // AUDIT FIX D (v0.2.0): STDOUT/STDERR are read asynchronously and the
        // timeout actually applies — a hanging xray.exe is killed with its
        // whole process tree instead of blocking the read forever.
        var start = new ProcessStartInfo
        {
            FileName = _paths.BridgeXrayPath,
            Arguments = $"run -test -c \"{localConfigPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(_paths.BridgeXrayPath) ?? _paths.ProgramDataDir,
        };

        var outcome = await ProcessRunner.RunAsync(start, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (outcome.TimedOut)
        {
            return ValidationOutcome.Fail(
                outcome.Output,
                "اعتبارسنجی محلی در ۱۵ ثانیه پاسخ نداد؛ پردازش و درخت فرزندان آن متوقف شد. " + outcome.Error);
        }

        var output = (outcome.Output + outcome.Error).Trim();
        return outcome.ExitCode == 0
            ? ValidationOutcome.Ok(output)
            : ValidationOutcome.Fail(output, $"کد خروج {outcome.ExitCode}");
    }

    public async Task RollbackBridgeAsync(BackupEntry? backup, bool wasRunningBefore, CancellationToken ct)
    {
        await RollbackInternalAsync(
            backup is not null && backup.Files.TryGetValue("office-bridge.json", out var file)
                ? await File.ReadAllTextAsync(Path.Combine(_paths.BackupsDir, backup.Id, file), ct).ConfigureAwait(false)
                : null,
            taskExisted: true,
            wasRunningBefore,
            ct).ConfigureAwait(false);
    }

    public async Task UninstallBridgeAsync(bool removeFiles, CancellationToken ct)
    {
        await StopOurProcessesAsync(ct).ConfigureAwait(false);
        await _scheduler.DeleteTaskAsync(ct).ConfigureAwait(false);
        if (removeFiles)
        {
            TryDelete(_paths.BridgeConfigPath);
            TryDelete(_paths.BridgeXrayPath);
        }
    }

    // ---------------------------------------------------------------- internals

    private async Task<string> RollbackInternalAsync(
        string? previousConfig,
        bool taskExisted,
        bool wasRunning,
        CancellationToken ct)
    {
        var report = new List<string>();

        await StopOurProcessesAsync(ct).ConfigureAwait(false);
        if (previousConfig is not null)
        {
            await File.WriteAllTextAsync(_paths.BridgeConfigPath, previousConfig, ct).ConfigureAwait(false);
            report.Add("کانفیگ قبلی Bridge بازگردانی شد.");
            if (wasRunning)
            {
                var pid = StartBridgeProcess();
                report.Add($"پردازش قبلی با PID {pid} راه‌اندازی مجدد شد.");
            }
        }
        else
        {
            TryDelete(_paths.BridgeConfigPath);
            report.Add("کانفیگ Bridge حذف شد (نصب اولیه بود).");
        }

        if (!taskExisted)
        {
            await _scheduler.DeleteTaskAsync(ct).ConfigureAwait(false);
            report.Add("Task Scheduler حذف شد (پیش از نصب وجود نداشت).");
        }

        return string.Join(Environment.NewLine, report);
    }

    /// <summary>Test seam for the local validation run (see AUDIT FIX A tests).</summary>
    internal Func<string, CancellationToken, Task<ValidationOutcome>>? ValidationOverride { get; set; }

    /// <summary>Test seam for the bridge process start (returns a PID).</summary>
    internal Func<int>? StartProcessOverride { get; set; }

    private int StartBridgeProcess()
    {
        if (StartProcessOverride is not null)
        {
            return StartProcessOverride();
        }

        var start = new ProcessStartInfo
        {
            FileName = _paths.BridgeXrayPath,
            Arguments = $"run -c \"{_paths.BridgeConfigPath}\"",
            WorkingDirectory = _paths.ProgramDataDir,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("راه‌اندازی پردازش Bridge ناموفق بود.");
        Log.Information("Bridge process started with PID {Pid}", process.Id);
        return process.Id;
    }

    private async Task<int> StopOurProcessesAsync(CancellationToken ct)
    {
        var stopped = 0;
        foreach (var pid in await FindOurProcessIdsAsync(ct).ConfigureAwait(false))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
                stopped++;
                Log.Information("Bridge process {Pid} stopped", pid);
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed stopping bridge PID {Pid}", pid);
            }
        }

        return stopped;
    }

    private async Task<List<int>> FindOurProcessIdsAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new List<int>();
        }

        // Only processes whose command line references OUR config file are ours.
        // v2rayN's own xray.exe is never touched.
        const string script = """
            Get-CimInstance Win32_Process -Filter "Name='xray.exe'" |
              Where-Object { $_.CommandLine -like '*office-bridge.json*' } |
              Select-Object ProcessId, CommandLine |
              ConvertTo-Json -Compress
            """;

        var output = await RunPowerShellAsync(script, ct).ConfigureAwait(false);
        return ParseProcessIds(output);
    }

    internal static List<int> ParseProcessIds(string json)
    {
        var ids = new List<int>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return ids;
        }

        try
        {
            var node = JsonNode.Parse(json.Trim());
            switch (node)
            {
                case JsonArray array:
                    foreach (var item in array.OfType<JsonObject>())
                    {
                        if (item["ProcessId"]?.GetValue<int>() is { } id)
                        {
                            ids.Add(id);
                        }
                    }

                    break;
                case JsonObject single:
                    if (single["ProcessId"]?.GetValue<int>() is { } singleId)
                    {
                        ids.Add(singleId);
                    }

                    break;
            }
        }
        catch (FormatException)
        {
            // Empty output means no matching processes.
        }

        return ids;
    }

    private static async Task<string> RunPowerShellAsync(string script, CancellationToken ct)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(start);
        if (process is null)
        {
            return string.Empty;
        }

        var output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return output ?? string.Empty;
    }

    internal static Task<string> RunPowerShellForScriptAsync(string script, CancellationToken ct)
        => RunPowerShellAsync(script, ct);

    private static bool IsPidAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string ReadVersion(string binaryPath)
    {
        try
        {
            // Bounded-lifetime read of the version line (same fix as D — the
            // synchronous ReadToEnd + WaitForExit pattern could hang forever).
            var firstLine = ProcessRunner.ReadFirstLineAsync(binaryPath, "version", TimeSpan.FromSeconds(10), CancellationToken.None)
                .GetAwaiter().GetResult();
            return string.IsNullOrEmpty(firstLine) ? "unknown" : firstLine;
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    private static string? Sha256File(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string? ReadLogTail(string path, int lines)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var tail = File.ReadLines(path).Reverse().Take(lines).Reverse().ToList();
            return string.Join(Environment.NewLine, tail);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            Log.Warning(ex, "Could not delete {Path}", path);
        }
    }
}
