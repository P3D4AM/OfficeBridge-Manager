using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;
using Serilog;

namespace OfficeBridgeManager.Infrastructure.Remote;

/// <summary>
/// Safe deployment of the portal on the VPS:
///  - every write path passes the PathPolicy allow-list,
///  - existing files are proven OfficeBridge-owned before replacement,
///  - the new config is staged, validated with "xray run -test", then atomically swapped,
///  - any failure rolls back to the previous state.
/// The x-ui service, its config and every other foreign resource are untouchable.
/// </summary>
public sealed class VpsDeploymentService : IVpsDeploymentService
{
    private readonly ISshService _ssh;
    private readonly IXrayConfigService _configs;
    private readonly ISettingsService _settings;
    private readonly IPathProvider _paths;

    public VpsDeploymentService(
        ISshService ssh,
        IXrayConfigService configs,
        ISettingsService settings,
        IPathProvider paths)
    {
        _ssh = ssh;
        _configs = configs;
        _settings = settings;
        _paths = paths;
    }

    public async Task<PortAvailabilityReport> CheckPortAvailabilityAsync(CancellationToken ct)
    {
        var settings = _settings.Current;
        var result = await _ssh.RunCommandAsync(SafeCommand.ListeningPorts(), ct).ConfigureAwait(false);

        var listeners = ParseListeners(result.Output);
        var portalListeners = listeners.Where(l => l.Port == settings.Vps.PortalPort).ToList();
        var tunnelListeners = listeners.Where(l => l.Port == settings.Vps.LocalTunnelPort).ToList();

        var active = (await _ssh.RunCommandAsync(
            SafeCommand.SystemctlIsActive(WellKnown.PortalServiceName), ct).ConfigureAwait(false)).Output.Trim();

        // Listeners belonging to our own (active) portal service are fine — redeploy.
        var oursRunning = string.Equals(active, "active", StringComparison.Ordinal);

        bool IsForeign(ListeningPort l) =>
            !(oursRunning && (l.Process?.Contains("xray", StringComparison.OrdinalIgnoreCase) ?? false));

        var portalFree = !portalListeners.Any(IsForeign);
        var tunnelFree = !tunnelListeners.Any(IsForeign);

        var occupied = portalListeners.Concat(tunnelListeners)
            .Where(l => IsForeign(l))
            .Select(l => $"پورت {l.Port} در حال استفاده توسط {l.Process ?? "فرایند ناشناس"} است.")
            .Distinct()
            .ToList();

        return new PortAvailabilityReport(
            settings.Vps.PortalPort,
            portalFree,
            settings.Vps.LocalTunnelPort,
            tunnelFree,
            occupied);
    }

    public async Task<ValidationOutcome> ValidatePortalConfigOnVpsAsync(string portalConfigContent, CancellationToken ct)
    {
        var settings = _settings.Current;
        var tempPath = WellKnown.RemotePortalConfigPath + ".validate-tmp";

        EnsureWritable(tempPath);

        await RunAsync(SafeCommand.MkdirP(WellKnown.RemoteConfigDir), ct).ConfigureAwait(false);
        await RunAsync(SafeCommand.MkdirP(WellKnown.RemoteLogDir), ct).ConfigureAwait(false);
        await _ssh.WriteTextFileAsync(tempPath, portalConfigContent, ct).ConfigureAwait(false);
        try
        {
            var test = await _ssh.RunCommandAsync(
                SafeCommand.ValidateConfig(settings.Vps.XrayBinaryPath, tempPath), ct).ConfigureAwait(false);
            return test.IsSuccess
                ? ValidationOutcome.Ok(test.Output.Trim())
                : ValidationOutcome.Fail(test.Output.Trim(), test.Error);
        }
        finally
        {
            await TryRunAsync(SafeCommand.RemoveFile(tempPath), ct).ConfigureAwait(false);
        }
    }

    public async Task<PortalInstallResult> InstallPortalAsync(DeploymentContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.PortalConfigJson ??= _configs.GeneratePortalConfig(ctx.Settings, ctx.ProfileUuid);
        ctx.PortalUnitContent ??= _configs.GeneratePortalSystemdUnit(ctx.Settings);

        var log = new List<string>();
        var configPath = WellKnown.RemotePortalConfigPath;
        var unitPath = WellKnown.RemotePortalUnitPath;

        try
        {
            // 1. Ensure our own directories exist (never touching anything else).
            await RunAsync(SafeCommand.MkdirP(WellKnown.RemoteConfigDir), ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.MkdirP(WellKnown.RemoteLogDir), ct).ConfigureAwait(false);

            // 2. Prove that pre-existing files belong to OfficeBridge
            //    (skipped in restore mode — the operator asked to rebuild our paths).
            if (!ctx.RestoreMode)
            {
                var existingConfig = await _ssh.ReadTextFileAsync(configPath, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(existingConfig) && !_configs.LooksLikeManagedConfig(existingConfig, ctx.Settings.Vps))
                {
                    throw new InvalidOperationException(
                        "فایل portal.json موجود ساختار OfficeBridge را ندارد؛ برای امنیت، جایگزینی متوقف شد.");
                }

                var existingUnit = await _ssh.ReadTextFileAsync(unitPath, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(existingUnit) && !_configs.LooksLikeManagedUnit(existingUnit))
                {
                    throw new InvalidOperationException(
                        "فایل سرویس موجود متعلق به OfficeBridge نیست؛ جایگزینی متوقف شد.");
                }
            }

            // 3. Stage the new config, validate, then atomically swap.
            var stagedConfig = configPath + ".new";
            EnsureWritable(stagedConfig);
            await _ssh.WriteTextFileAsync(stagedConfig, ctx.PortalConfigJson, ct).ConfigureAwait(false);
            var validation = await _ssh.RunCommandAsync(
                SafeCommand.ValidateConfig(ctx.Settings.Vps.XrayBinaryPath, stagedConfig), ct).ConfigureAwait(false);
            if (!validation.IsSuccess)
            {
                throw new InvalidOperationException("اعتبارسنجی کانفیگ جدید روی VPS رد شد: "
                    + validation.Output.Trim());
            }

            await RunAsync(SafeCommand.MoveAtomic(stagedConfig, configPath), ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.Chmod("600", configPath), ct).ConfigureAwait(false);
            log.Add("کانفیگ Portal جایگزینی اتمیک شد.");

            // 4. Same staged dance for the systemd unit.
            var stagedUnit = unitPath + ".new";
            EnsureWritable(stagedUnit);
            await _ssh.WriteTextFileAsync(stagedUnit, ctx.PortalUnitContent, ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.MoveAtomic(stagedUnit, unitPath), ct).ConfigureAwait(false);
            log.Add("فایل سرویس systemd نصب شد.");

            // 5. Activate.
            await RunAsync(SafeCommand.DaemonReload(), ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.SystemctlAction(WellKnown.PortalServiceName, "enable"), ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.SystemctlAction(WellKnown.PortalServiceName, "restart"), ct).ConfigureAwait(false);

            var pid = await WaitForActiveAsync(ct, attempts: 10).ConfigureAwait(false);
            if (pid is null)
            {
                var status = await _ssh.RunCommandAsync(
                    SafeCommand.SystemctlStatusBrief(WellKnown.PortalServiceName), ct).ConfigureAwait(false);
                throw new InvalidOperationException("سرویس Portal فعال نشد:\n" + status.Output.Trim());
            }

            log.Add($"سرویس فعال شد (PID {pid}).");
            return new PortalInstallResult(true, null, string.Join(Environment.NewLine, log), false, null);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Portal installation failed; rolling back");
            var rollback = await RollbackPortalAsync(ctx.PreDeploymentBackup, ct).ConfigureAwait(false);
            return new PortalInstallResult(
                false,
                ex.Message,
                string.Join(Environment.NewLine, log),
                true,
                rollback.Report);
        }
    }

    public async Task<RollbackOutcome> RollbackPortalAsync(BackupEntry? backup, CancellationToken ct)
    {
        var report = new List<string>();
        var configPath = WellKnown.RemotePortalConfigPath;
        var unitPath = WellKnown.RemotePortalUnitPath;

        // Fresh install (nothing existed before): remove everything we own.
        if (backup is null || !backup.Files.TryGetValue("portal.json", out var backupConfigFile))
        {
            await DisableIfOursOrMissingAsync(unitPath, ct).ConfigureAwait(false);
            await RemoveOursAsync(configPath, isUnit: false, ct).ConfigureAwait(false);
            await RemoveOursAsync(unitPath, isUnit: true, ct).ConfigureAwait(false);
            await TryRunAsync(SafeCommand.TryRemoveEmptyDir(WellKnown.RemoteConfigDir), ct).ConfigureAwait(false);
            await TryRunAsync(SafeCommand.TryRemoveEmptyDir(WellKnown.RemoteLogDir), ct).ConfigureAwait(false);
            await TryRunAsync(SafeCommand.DaemonReload(), ct).ConfigureAwait(false);
            report.Add("وضعیت پیش از نصب (بدون فایل) بازگردانی شد؛ فایل‌های OfficeBridge حذف شدند.");
            return new RollbackOutcome(true, string.Join(Environment.NewLine, report));
        }

        // Restore from the locally stored backup copy.
        var backupDir = Path.Combine(_paths.BackupsDir, backup.Id);
        var backupConfigPath = Path.Combine(backupDir, backupConfigFile);
        if (!File.Exists(backupConfigPath))
        {
            await DisableIfOursOrMissingAsync(unitPath, ct).ConfigureAwait(false);
            await RemoveOursAsync(configPath, isUnit: false, ct).ConfigureAwait(false);
            await RemoveOursAsync(unitPath, isUnit: true, ct).ConfigureAwait(false);
            await TryRunAsync(SafeCommand.TryRemoveEmptyDir(WellKnown.RemoteConfigDir), ct).ConfigureAwait(false);
            await TryRunAsync(SafeCommand.DaemonReload(), ct).ConfigureAwait(false);
            report.Add("فایل پشتیبان محلی یافت نشد؛ نصب کاملاً حذف شد.");
            return new RollbackOutcome(true, string.Join(Environment.NewLine, report));
        }

        try
        {
            var previousConfig = await File.ReadAllTextAsync(backupConfigPath, ct).ConfigureAwait(false);

            // Stage + validate the old config, then swap back.
            var staged = configPath + ".restore";
            EnsureWritable(staged);
            await _ssh.WriteTextFileAsync(staged, previousConfig, ct).ConfigureAwait(false);
            var validation = await _ssh.RunCommandAsync(
                SafeCommand.ValidateConfig(_settings.Current.Vps.XrayBinaryPath, staged), ct).ConfigureAwait(false);
            if (!validation.IsSuccess)
            {
                throw new InvalidOperationException("کانفیگ پشتیبان دیگر معتبر نیست: " + validation.Output.Trim());
            }

            await RunAsync(SafeCommand.MoveAtomic(staged, configPath), ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.Chmod("600", configPath), ct).ConfigureAwait(false);

            // Unit: restore backed-up one when present, else the canonical current one.
            if (backup.Files.TryGetValue("xray-office-portal.service", out var backupUnitFile))
            {
                var backupUnitPath = Path.Combine(backupDir, backupUnitFile);
                if (File.Exists(backupUnitPath))
                {
                    var previousUnit = await File.ReadAllTextAsync(backupUnitPath, ct).ConfigureAwait(false);
                    var stagedUnit = unitPath + ".restore";
                    EnsureWritable(stagedUnit);
                    await _ssh.WriteTextFileAsync(stagedUnit, previousUnit, ct).ConfigureAwait(false);
                    await RunAsync(SafeCommand.MoveAtomic(stagedUnit, unitPath), ct).ConfigureAwait(false);
                }
            }

            await RunAsync(SafeCommand.DaemonReload(), ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.SystemctlAction(WellKnown.PortalServiceName, "enable"), ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.SystemctlAction(WellKnown.PortalServiceName, "restart"), ct).ConfigureAwait(false);

            var pid = await WaitForActiveAsync(ct, attempts: 10).ConfigureAwait(false);
            report.Add(pid is null
                ? "هشدار: سرویس پس از بازگردانی فعال نشد؛ وضعیت را با صفحه تشخیص بررسی کنید."
                : $"کانفیگ قبلی بازگردانی شد و سرویس با PID {pid} فعال است.");

            return new RollbackOutcome(true, string.Join(Environment.NewLine, report));
        }
        catch (Exception ex)
        {
            // Restoring failed: remove the deployment entirely (clean state) and say so.
            await DisableIfOursOrMissingAsync(unitPath, ct).ConfigureAwait(false);
            await RemoveOursAsync(configPath, isUnit: false, ct).ConfigureAwait(false);
            await RemoveOursAsync(unitPath, isUnit: true, ct).ConfigureAwait(false);
            await TryRunAsync(SafeCommand.TryRemoveEmptyDir(WellKnown.RemoteConfigDir), ct).ConfigureAwait(false);
            await TryRunAsync(SafeCommand.DaemonReload(), ct).ConfigureAwait(false);
            report.Add("بازگردانی ناموفق بود (" + ex.Message + ")؛ نصب کاملاً حذف شد.");
            return new RollbackOutcome(false, string.Join(Environment.NewLine, report));
        }
    }

    public async Task<ServiceSnapshot> GetPortalStatusAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return ServiceSnapshot.Unknown(ManagedServiceKind.Portal);
        }

        var active = (await _ssh.RunCommandAsync(
            SafeCommand.SystemctlIsActive(WellKnown.PortalServiceName), ct).ConfigureAwait(false)).Output.Trim();
        var enabled = (await _ssh.RunCommandAsync(
            SafeCommand.SystemctlIsEnabled(WellKnown.PortalServiceName), ct).ConfigureAwait(false)).Output.Trim();

        int? pid = null;
        var pidText = (await _ssh.RunCommandAsync(
            SafeCommand.SystemctlMainPid(WellKnown.PortalServiceName), ct).ConfigureAwait(false)).Output.Trim();
        if (int.TryParse(pidText, out var parsedPid) && parsedPid > 0)
        {
            pid = parsedPid;
        }

        var statusText = (await _ssh.RunCommandAsync(
            SafeCommand.SystemctlStatusBrief(WellKnown.PortalServiceName), ct).ConfigureAwait(false)).Output.Trim();
        var journal = (await _ssh.RunCommandAsync(
            SafeCommand.JournalTail(WellKnown.PortalServiceName, 50), ct).ConfigureAwait(false)).Output.Trim();

        var state = active switch
        {
            "active" => ServiceState.Running,
            "inactive" or "deactivating" => ServiceState.Stopped,
            "failed" => ServiceState.Failed,
            _ => ServiceState.Unknown,
        };

        if (state == ServiceState.Unknown && string.IsNullOrWhiteSpace(statusText) is false && statusText.Contains("could not be found", StringComparison.OrdinalIgnoreCase))
        {
            state = ServiceState.NotInstalled;
        }

        return new ServiceSnapshot
        {
            Kind = ManagedServiceKind.Portal,
            State = state,
            Enabled = enabled.StartsWith("enabled", StringComparison.OrdinalIgnoreCase),
            Pid = pid,
            Description = "سرویس Xray Portal روی VPS (xray-office-portal)",
            StatusText = statusText,
            RecentLog = journal,
        };
    }

    public async Task<ServiceControlResult> ControlPortalAsync(ServiceAction action, CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return new ServiceControlResult
            {
                Action = action,
                Kind = ManagedServiceKind.Portal,
                Success = false,
                Message = "اتصال SSH برقرار نیست؛ ابتدا اتصال را برقرار کنید.",
            };
        }

        var command = action switch
        {
            ServiceAction.Start => "start",
            ServiceAction.Stop => "stop",
            ServiceAction.Restart => "restart",
            ServiceAction.Enable => "enable",
            ServiceAction.Disable => "disable",
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

        var result = await _ssh.RunCommandAsync(
            SafeCommand.SystemctlAction(WellKnown.PortalServiceName, command), ct).ConfigureAwait(false);
        var success = result.IsSuccess
            || (action == ServiceAction.Disable && result.Output.Contains("not found", StringComparison.OrdinalIgnoreCase));

        return new ServiceControlResult
        {
            Action = action,
            Kind = ManagedServiceKind.Portal,
            Success = success,
            Message = success
                ? $"دستور {action} روی سرویس Portal انجام شد."
                : $"اجرای {action} روی سرویس Portal ناموفق بود.",
            Detail = (result.Output + result.Error).Trim(),
        };
    }

    public async Task UninstallPortalAsync(CancellationToken ct)
    {
        // AUDIT FIX B (v0.2.0): ownership is verified BEFORE any service is
        // stopped. A foreign unit that merely shares our service name must
        // never be disabled — and a refusal is reported, not swallowed.
        var unit = await _ssh.ReadTextFileAsync(WellKnown.RemotePortalUnitPath, ct).ConfigureAwait(false);
        if (unit is not null && !_configs.LooksLikeManagedUnit(unit))
        {
            Log.Warning("Refusing to uninstall: unit {Unit} is not owned by OfficeBridge", WellKnown.RemotePortalUnitPath);
            throw new InvalidOperationException(
                "سرویس موجود با نام xray-office-portal متعلق به OfficeBridge نیست؛ حذف آن متوقف شد. فایل سرویس توسط برنامه دیگری مدیریت می‌شود.");
        }

        // Verified ours (or absent): now disable+stop, then remove our files.
        await TryRunAsync(SafeCommand.SystemctlAction(WellKnown.PortalServiceName, "disable --now"), ct).ConfigureAwait(false);
        await RemoveOursAsync(WellKnown.RemotePortalConfigPath, isUnit: false, ct).ConfigureAwait(false);
        await RemoveOursAsync(WellKnown.RemotePortalUnitPath, isUnit: true, ct).ConfigureAwait(false);
        await TryRunAsync(SafeCommand.TryRemoveEmptyDir(WellKnown.RemoteConfigDir), ct).ConfigureAwait(false);
        await TryRunAsync(SafeCommand.DaemonReload(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes a remote file ONLY when it looks like ours — a foreign file at
    /// the same path is preserved untouched.
    /// </summary>
    private async Task RemoveOursAsync(string path, bool isUnit, CancellationToken ct)
    {
        var content = await _ssh.ReadTextFileAsync(path, ct).ConfigureAwait(false);
        if (content is null)
        {
            return;
        }

        var ours = isUnit
            ? _configs.LooksLikeManagedUnit(content)
            : _configs.LooksLikeManagedConfig(content, _settings.Current.Vps);
        if (ours)
        {
            await TryRunAsync(SafeCommand.RemoveFile(path), ct).ConfigureAwait(false);
        }
        else
        {
            Log.Warning("Refusing to remove non-OfficeBridge file at {Path}", path);
        }
    }

    /// <summary>
    /// Disables the portal service only when the unit is ours or absent —
    /// a foreign unit under this name is never touched.
    /// </summary>
    private async Task DisableIfOursOrMissingAsync(string unitPath, CancellationToken ct)
    {
        var unit = await _ssh.ReadTextFileAsync(unitPath, ct).ConfigureAwait(false);
        if (unit is null || _configs.LooksLikeManagedUnit(unit))
        {
            await TryRunAsync(
                SafeCommand.SystemctlAction(WellKnown.PortalServiceName, "disable --now"), ct).ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------- helpers

    private async Task<RemoteCommandResult> RunAsync(string command, CancellationToken ct)
    {
        var result = await _ssh.RunCommandAsync(command, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException("فرمان راه دور ناموفق بود (" + result.ExitCode + "): "
                + (result.Output + result.Error).Trim());
        }

        return result;
    }

    private async Task TryRunAsync(string command, CancellationToken ct)
    {
        try
        {
            await _ssh.RunCommandAsync(command, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Tolerated remote command failure: {Command}", command);
        }
    }

    private async Task<int?> WaitForActiveAsync(CancellationToken ct, int attempts)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }

            var active = (await _ssh.RunCommandAsync(
                SafeCommand.SystemctlIsActive(WellKnown.PortalServiceName), ct).ConfigureAwait(false)).Output.Trim();
            if (string.Equals(active, "active", StringComparison.Ordinal))
            {
                var pidText = (await _ssh.RunCommandAsync(
                    SafeCommand.SystemctlMainPid(WellKnown.PortalServiceName), ct).ConfigureAwait(false)).Output.Trim();
                return int.TryParse(pidText, out var pid) && pid > 0 ? pid : 0;
            }
        }

        return null;
    }

    private void EnsureWritable(string remotePath)
    {
        var policy = PathPolicy.CheckAccess(remotePath, FileAccessIntent.Write, _settings.Current.Vps);
        if (!policy.Allowed)
        {
            throw new InvalidOperationException("سیاست مسیر رد شد: " + policy.Reason);
        }
    }

    private static List<ListeningPort> ParseListeners(string ssOutput)
    {
        var listeners = new List<ListeningPort>();
        foreach (var rawLine in ssOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("State", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var token in tokens)
            {
                // Local address looks like *:443, 0.0.0.0:443, [::]:18080, 127.0.0.1:18080.
                if (!token.Contains(':', StringComparison.Ordinal))
                {
                    continue;
                }

                var lastColon = token.LastIndexOf(':');
                if (lastColon <= 0 || lastColon == token.Length - 1)
                {
                    continue;
                }

                var portText = token[(lastColon + 1)..];
                if (!int.TryParse(portText, out var port))
                {
                    continue;
                }

                string? process = null;
                var usersIndex = line.IndexOf("users:(", StringComparison.Ordinal);
                if (usersIndex >= 0)
                {
                    process = line[(usersIndex + 7)..].TrimEnd(')').Trim();
                }

                listeners.Add(new ListeningPort(port, process));
                break;
            }
        }

        return listeners;
    }

    private sealed record ListeningPort(int Port, string? Process);
}
