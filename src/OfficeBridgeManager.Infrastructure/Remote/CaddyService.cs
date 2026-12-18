using System.Globalization;
using System.Text.RegularExpressions;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;
using Serilog;

namespace OfficeBridgeManager.Infrastructure.Remote;

/// <summary>
/// Safe Caddy management:
///  - detects version + Caddyfile (never assumes the standard path),
///  - merges ONLY our marker-wrapped site blocks (idempotent),
///  - backs the Caddyfile up, stages the candidate, validates with
///    "caddy validate", swaps atomically, reloads and verifies,
///  - rolls the previous file back when anything fails.
/// Sites of the user are never removed or rewritten.
/// </summary>
public sealed partial class CaddyService : ICaddyService
{
    private readonly ISshService _ssh;
    private readonly ISettingsService _settings;

    public CaddyService(ISshService ssh, ISettingsService settings)
    {
        _ssh = ssh;
        _settings = settings;
    }

    // ------------------------------------------------------------------ detection

    public async Task<CaddySnapshot> DetectAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return new CaddySnapshot(false, null, _settings.Current.Vps.CaddyfilePath, false, null, false,
                "unknown", "اتصال SSH برقرار نیست؛ تشخیص Caddy ممکن نیست.");
        }

        var detail = new List<string>();

        var versionOutput = (await _ssh.RunCommandAsync(SafeCommand.CaddyVersion(), ct).ConfigureAwait(false)).Output.Trim();
        var installed = versionOutput.Length > 0 && !versionOutput.Contains("command not found", StringComparison.OrdinalIgnoreCase);
        var version = installed ? FirstLine(versionOutput) : null;
        if (!installed)
        {
            detail.Add("Caddy روی VPS نصب نیست.");
        }

        // Caddyfile path: the user's setting is the starting point, but the
        // unit's ExecStart is authoritative when it names another file.
        var path = _settings.Current.Vps.CaddyfilePath;
        var unit = (await _ssh.RunCommandAsync(SafeCommand.CaddyUnitDefinition(), ct).ConfigureAwait(false)).Output;
        var unitPath = ParseCaddyfileFromUnit(unit);
        if (unitPath is not null && !string.Equals(unitPath, path, StringComparison.Ordinal))
        {
            path = unitPath;
            detail.Add("مسیر Caddyfile از سرویس systemd شناسایی شد: " + path);
        }

        var content = await _ssh.ReadTextFileAsync(path, ct).ConfigureAwait(false);
        var serviceState = (await _ssh.RunCommandAsync(
            SafeCommand.SystemctlIsActive(WellKnown.CaddyServiceName), ct).ConfigureAwait(false)).Output.Trim();

        return new CaddySnapshot(
            installed,
            version,
            path,
            content is not null,
            content,
            content is not null && CaddyfileMerge.HasManagedBlocks(content),
            serviceState,
            detail.Count == 0 ? "Caddy شناسایی شد." : string.Join(Environment.NewLine, detail));
    }

    internal static string? ParseCaddyfileFromUnit(string unitOutput)
    {
        var match = ExecStartRegex().Match(unitOutput);
        return match.Success ? match.Groups[1].Value : null;
    }

    // ------------------------------------------------------------------ plan / validate

    public async Task<(string Content, bool Changed, IReadOnlyList<string> Changes)> BuildPlanAsync(CancellationToken ct)
    {
        var s = _settings.Current;
        var current = await _ssh.ReadTextFileAsync(s.Vps.CaddyfilePath, ct).ConfigureAwait(false) ?? string.Empty;
        return CaddyfileMerge.Merge(current, s.Integration.Domain, s.Integration.InternalHttpsPort, s.Vps.LocalTunnelPort);
    }

    public async Task<ValidationOutcome> ValidateCandidateAsync(string candidateContent, CancellationToken ct)
    {
        var s = _settings.Current;
        var staged = s.Vps.CaddyfilePath + ".obm-new";
        EnsureWritable(staged);
        await RunAsync(SafeCommand.MkdirP(WellKnown.RemoteBackupDir), ct).ConfigureAwait(false);
        await _ssh.WriteTextFileAsync(staged, candidateContent, ct).ConfigureAwait(false);
        try
        {
            var validation = await _ssh.RunCommandAsync(SafeCommand.CaddyValidate(staged), ct).ConfigureAwait(false);
            return validation.IsSuccess
                ? ValidationOutcome.Ok(validation.Output.Trim())
                : ValidationOutcome.Fail(validation.Output.Trim(), validation.Error);
        }
        finally
        {
            await TryRunAsync(SafeCommand.RemoveFile(staged), ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ apply

    public async Task<CaddyApplyResult> ApplyAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return new CaddyApplyResult(false, "اتصال SSH برقرار نیست.", null, false, null);
        }

        var s = _settings.Current;
        var path = s.Vps.CaddyfilePath;
        var (candidate, changed, changes) = await BuildPlanAsync(ct).ConfigureAwait(false);
        if (!changed)
        {
            return new CaddyApplyResult(true, null,
                "Caddyfile از قبل تنظیمات محصول را دارد (اجرای مجدد بدون تغییر).", false, null);
        }

        var log = new List<string>(changes);
        var backupDir = WellKnown.RemoteBackupDir;
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var backupPath = $"{backupDir}/caddyfile-{stamp}";

        try
        {
            await RunAsync(SafeCommand.MkdirP(backupDir), ct).ConfigureAwait(false);

            // 1. Backup the current Caddyfile (only when one exists).
            var current = await _ssh.ReadTextFileAsync(path, ct).ConfigureAwait(false);
            if (current is not null)
            {
                await RunAsync(SafeCommand.CopyFile(path, backupPath), ct).ConfigureAwait(false);
                log.Add("پشتیبان Caddyfile تهیه شد: " + backupPath);
            }

            // 2. Stage + validate BEFORE swapping.
            var staged = path + ".obm-new";
            EnsureWritable(staged);
            await _ssh.WriteTextFileAsync(staged, candidate, ct).ConfigureAwait(false);
            var validation = await _ssh.RunCommandAsync(SafeCommand.CaddyValidate(staged), ct).ConfigureAwait(false);
            if (!validation.IsSuccess)
            {
                throw new InvalidOperationException("caddy validate کاندید را رد کرد: " + validation.Output.Trim());
            }

            log.Add("کانفیگ کاندید با caddy validate تأیید شد.");

            // 3. Atomic swap + reload.
            await RunAsync(SafeCommand.MoveAtomic(staged, path), ct).ConfigureAwait(false);
            log.Add("Caddyfile جایگزینی اتمیک شد.");

            var reload = await ReloadAsync(path, ct).ConfigureAwait(false);
            if (!reload)
            {
                throw new InvalidOperationException("بارگذاری مجدد Caddy پس از اعمال ناموفق بود.");
            }

            log.Add("Caddy بارگذاری مجدد (reload) شد.");

            // 4. Verify: the live service answers and still validates.
            var active = (await _ssh.RunCommandAsync(
                SafeCommand.SystemctlIsActive(WellKnown.CaddyServiceName), ct).ConfigureAwait(false)).Output.Trim();
            var finalValidation = await _ssh.RunCommandAsync(SafeCommand.CaddyValidate(path), ct).ConfigureAwait(false);
            if (active != "active" || !finalValidation.IsSuccess)
            {
                throw new InvalidOperationException(
                    "وضعیت نهایی Caddy قابل تأیید نیست (state: " + active + ").");
            }

            log.Add("سرویس Caddy فعال است و Caddyfile نهایی معتبر است.");
            return new CaddyApplyResult(true, null, string.Join(Environment.NewLine, log), false, backupPath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Caddy apply failed; rolling back");
            var rollback = await RestoreBackupAsync(path, backupPath, ct).ConfigureAwait(false);
            return new CaddyApplyResult(false, ex.Message, string.Join(Environment.NewLine, log),
                rollback.Success, rollback.Detail);
        }
    }

    public async Task<CaddyApplyResult> RollbackAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return new CaddyApplyResult(false, "اتصال SSH برقرار نیست.", null, false, null);
        }

        // Newest caddyfile-* backup in our directory.
        var listing = (await _ssh.RunCommandAsync($"ls -1 {Quote(WellKnown.RemoteBackupDir)}/caddyfile-* 2>/dev/null | tail -n 1", ct).ConfigureAwait(false)).Output.Trim();
        if (listing.Length == 0)
        {
            return new CaddyApplyResult(false, "پشتیبانی از Caddyfile یافت نشد.", null, false, null);
        }

        var result = await RestoreBackupAsync(_settings.Current.Vps.CaddyfilePath, listing, ct).ConfigureAwait(false);
        return new CaddyApplyResult(result.Success, result.Error, result.Detail, result.Success, result.Detail);
    }

    private async Task<(bool Success, string? Error, string? Detail)> RestoreBackupAsync(string caddyfilePath, string backupPath, CancellationToken ct)
    {
        try
        {
            var content = await _ssh.ReadTextFileAsync(backupPath, ct).ConfigureAwait(false);
            if (content is null)
            {
                return (false, "محتوای پشتیبان قابل خواندن نیست.", null);
            }

            var staged = caddyfilePath + ".obm-restore";
            EnsureWritable(staged);
            await _ssh.WriteTextFileAsync(staged, content, ct).ConfigureAwait(false);
            var validation = await _ssh.RunCommandAsync(SafeCommand.CaddyValidate(staged), ct).ConfigureAwait(false);
            if (!validation.IsSuccess)
            {
                throw new InvalidOperationException("پشتیبان دیگر معتبر نیست: " + validation.Output.Trim());
            }

            await RunAsync(SafeCommand.MoveAtomic(staged, caddyfilePath), ct).ConfigureAwait(false);
            var reloaded = await ReloadAsync(caddyfilePath, ct).ConfigureAwait(false);

            // The FILE restoration is the rollback itself; a failing reload is
            // reported loudly instead of downgrading the whole restore.
            return (true, null, "Caddyfile قبلی بازگردانی شد."
                + (reloaded ? " بارگذاری مجدد هم موفق بود." : " هشدار: بارگذاری مجدد پس از بازگردانی ناموفق بود؛ سرویس Caddy را دستی بررسی کنید."));
        }
        catch (Exception ex)
        {
            // A failed rollback is reported as a failure — never claimed as success.
            return (false, "بازگردانی ناموفق بود: " + ex.Message, ex.Message);
        }
    }

    private async Task<bool> ReloadAsync(string caddyfilePath, CancellationToken ct)
    {
        // Reload through the admin API first; the systemd unit reload as fallback.
        var reload = await _ssh.RunCommandAsync(SafeCommand.CaddyReload(caddyfilePath), ct).ConfigureAwait(false);
        if (reload.IsSuccess)
        {
            return true;
        }

        Log.Warning("caddy reload failed, falling back to systemctl reload: {Output}", (reload.Output + reload.Error).Trim());
        var systemctl = await _ssh.RunCommandAsync(
            SafeCommand.SystemctlAction(WellKnown.CaddyServiceName, "reload"), ct).ConfigureAwait(false);
        return systemctl.IsSuccess;
    }

    public async Task<ServiceSnapshot> GetCaddyServiceStatusAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return ServiceSnapshot.Unknown(ManagedServiceKind.Caddy);
        }

        var active = (await _ssh.RunCommandAsync(
            SafeCommand.SystemctlIsActive(WellKnown.CaddyServiceName), ct).ConfigureAwait(false)).Output.Trim();
        var statusText = (await _ssh.RunCommandAsync(
            SafeCommand.SystemctlStatusBrief(WellKnown.CaddyServiceName), ct).ConfigureAwait(false)).Output.Trim();
        var journal = (await _ssh.RunCommandAsync(
            SafeCommand.JournalTail(WellKnown.CaddyServiceName, 50), ct).ConfigureAwait(false)).Output.Trim();

        var state = active switch
        {
            "active" => ServiceState.Running,
            "inactive" or "deactivating" => ServiceState.Stopped,
            "failed" => ServiceState.Failed,
            _ => ServiceState.Unknown,
        };

        return new ServiceSnapshot
        {
            Kind = ManagedServiceKind.Caddy,
            State = state,
            Description = "Caddy (وب‌سرور داخلی و عمومی با TLS خودکار)",
            StatusText = statusText,
            RecentLog = journal,
        };
    }

    // ------------------------------------------------------------------ certificate / ACME

    public async Task<CaddyCertificateReport> InspectInternalCertificateAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return new CaddyCertificateReport(false, null, 0, false, "اتصال SSH برقرار نیست.");
        }

        var s = _settings.Current;
        var cert = (await _ssh.RunCommandAsync(
            SafeCommand.CaddyInternalCertEndDate(s.Integration.Domain, s.Integration.InternalHttpsPort), ct).ConfigureAwait(false)).Output.Trim();

        DateTime? notAfter = null;
        var match = EndDateRegex().Match(cert);
        if (match.Success)
        {
            notAfter = DateTime.ParseExact(match.Groups[1].Value, "MMM d HH:mm:ss yyyy 'GMT'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        }

        // Port 80 must stay reachable for HTTP-01 renewal.
        var ss = (await _ssh.RunCommandAsync(SafeCommand.ListeningPorts(), ct).ConfigureAwait(false)).Output;
        var port80 = ss.Split('\n').Any(l => l.Contains(":80 ", StringComparison.Ordinal) || l.Contains(":80\n", StringComparison.Ordinal));

        var days = notAfter.HasValue ? (int)Math.Floor((notAfter.Value - DateTime.UtcNow).TotalDays) : 0;
        return new CaddyCertificateReport(
            notAfter is not null,
            notAfter,
            days,
            port80,
            notAfter is null
                ? "گواهی Listener داخلی قابل خواندن نبود (هنوز صادر نشده یا Caddy فعال نیست)."
                : $"گواهی تا {notAfter:yyyy-MM-dd} معتبر است ({days} روز) — تمدید خودکار با HTTP-01 روی پورت 80."
                  + (port80 ? " پورت 80 فعال است." : " هشدار: پورت 80 فعال نیست؛ تمدید HTTP-01 ممکن نخواهد بود."));
    }

    // ------------------------------------------------------------------ helpers

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    [GeneratedRegex(@"--config[= ](/[\w./-]+)")]
    private static partial Regex ExecStartRegex();

    [GeneratedRegex(@"notAfter=(\w{3} \d{1,2} \d{2}:\d{2}:\d{2} \d{4} GMT)")]
    private static partial Regex EndDateRegex();

    private static string FirstLine(string output) => output.Split('\n', 2)[0].Trim();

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

    private void EnsureWritable(string remotePath)
    {
        var policy = PathPolicy.CheckAccess(remotePath, FileAccessIntent.Write, _settings.Current.Vps);
        if (!policy.Allowed)
        {
            throw new InvalidOperationException("سیاست مسیر رد شد: " + policy.Reason);
        }
    }
}
