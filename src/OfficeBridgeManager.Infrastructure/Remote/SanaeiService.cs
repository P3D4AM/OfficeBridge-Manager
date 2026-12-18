using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;
using Serilog;

namespace OfficeBridgeManager.Infrastructure.Remote;

/// <summary>
/// Safe integration with an existing Sanaei / X-UI panel:
///  - detection is strictly read-only (CLI version, sqlite3 -readonly, cat);
///  - the ONLY write is the xrayTemplateConfig settings row, updated inside
///    a transaction after a SQLite Backup API snapshot;
///  - the panel service is restarted solely after explicit user confirmation;
///  - every failure rolls the template value back and reports honestly.
/// /usr/local/x-ui/bin/config.json and x-ui.service are never written.
/// </summary>
public sealed partial class SanaeiService : ISanaeiService
{
    private readonly ISshService _ssh;
    private readonly ISettingsService _settings;
    private readonly IPathProvider _paths;

    public SanaeiService(ISshService ssh, ISettingsService settings, IPathProvider paths)
    {
        _ssh = ssh;
        _settings = settings;
        _paths = paths;
    }

    // ------------------------------------------------------------------ detection

    public async Task<SanaeiPanelSnapshot> DetectAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return new SanaeiPanelSnapshot
            {
                PanelBinaryFound = false,
                Support = SanaeiSupport.Unknown,
                DbPath = WellKnown.SanaeiDbPath,
                DbReadable = false,
                Sqlite3Available = false,
                TemplateKeyExists = false,
                TemplateKeyRowCount = 0,
                Inbounds = Array.Empty<SanaeiInboundInfo>(),
                Detail = "اتصال SSH برقرار نیست؛ تشخیص سنایی ممکن نیست.",
            };
        }

        var detail = new List<string>();

        // 1. Panel binary + version (CLI first, dpkg as fallback).
        var panelBinary = (await _ssh.RunCommandAsync(
            SafeCommand.FileExists("/usr/local/x-ui/x-ui"), ct).ConfigureAwait(false)).Output.Trim();
        var panelFound = panelBinary == "EXISTS";
        if (!panelFound)
        {
            detail.Add("باینری پنل در مسیر استاندارد یافت نشد (نصب غیراستاندارد؟).");
        }

        var versionOutput = (await _ssh.RunCommandAsync(SafeCommand.SanaeiPanelVersion(), ct).ConfigureAwait(false)).Output.Trim();
        var version = ParseVersionToken(versionOutput);
        if (version is null)
        {
            var dpkg = (await _ssh.RunCommandAsync(SafeCommand.SanaeiDpkgVersion(), ct).ConfigureAwait(false)).Output.Trim();
            version = ParseVersionToken(dpkg);
            if (version is not null)
            {
                detail.Add("نسخه از بسته dpkg خوانده شد.");
            }
        }

        // 2. Xray core version of the panel.
        var xrayVersion = FirstVersionLine((await _ssh.RunCommandAsync(
            SafeCommand.XrayVersion(_settings.Current.Vps.XrayBinaryPath), ct).ConfigureAwait(false)).Output);

        // 3. sqlite3 tool.
        var sqliteTool = (await _ssh.RunCommandAsync(SafeCommand.ToolCheck("sqlite3"), ct).ConfigureAwait(false)).Output.Trim();
        var sqliteAvailable = sqliteTool.Length > 0;
        if (!sqliteAvailable)
        {
            detail.Add("ابزار sqlite3 روی VPS نصب نیست؛ بدون آن هیچ تغییری انجام نمی‌شود.");
        }

        // 4. Database readability + settings table.
        var dbReadable = false;
        var templateRowCount = 0;
        string? template = null;
        var inbounds = new List<SanaeiInboundInfo>();

        if (sqliteAvailable)
        {
            var settingsTable = (await _ssh.RunCommandAsync(
                SafeCommand.SqliteScalar(WellKnown.SanaeiDbPath,
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='settings';"),
                ct).ConfigureAwait(false)).Output.Trim();
            if (settingsTable != "1")
            {
                detail.Add("جدول settings در پایگاه داده یافت نشد — ساختار ناشناخته است.");
            }
            else
            {
                dbReadable = true;
                templateRowCount = ParseInt((await _ssh.RunCommandAsync(
                    SafeCommand.SqliteScalar(WellKnown.SanaeiDbPath,
                        $"SELECT COUNT(*) FROM settings WHERE key='{WellKnown.SanaeiXrayTemplateKey}';"),
                    ct).ConfigureAwait(false)).Output);
                if (templateRowCount != 1)
                {
                    detail.Add($"رکورد xrayTemplateConfig دقیقاً یک بار باید موجود باشد (فعلی: {templateRowCount}).");
                }
                else
                {
                    var templateJson = (await _ssh.RunCommandAsync(
                        SafeCommand.SqliteJsonQuery(WellKnown.SanaeiDbPath,
                            $"SELECT value FROM settings WHERE key='{WellKnown.SanaeiXrayTemplateKey}';"),
                        ct).ConfigureAwait(false)).Output.Trim();
                    template = ExtractSqliteJsonValue(templateJson);
                    if (!IsParsableJson(template))
                    {
                        detail.Add("قالب Xray ذخیره‌شده در پنل ساختار JSON معتبر ندارد.");
                        template = null;
                    }
                }

                inbounds = await ReadInboundsAsync(ct).ConfigureAwait(false);
            }
        }

        // 5. Support classification — NEVER guessed.
        SanaeiSupport support;
        if (version is null)
        {
            support = SanaeiSupport.Unknown;
            detail.Add("نسخه پنل قابل تشخیص نبود؛ تغییرات غیرفعال است و فقط اطلاعات تشخیصی ارائه می‌شود.");
        }
        else if (version == WellKnown.SanaeiSupportedPanelVersion)
        {
            support = SanaeiSupport.Supported;
        }
        else
        {
            support = SanaeiSupport.Unverified;
            detail.Add($"نسخه پنل {version} با نسخه مورد پشتیبانی ({WellKnown.SanaeiSupportedPanelVersion}) مطابقت ندارد؛ تغییرات غیرفعال است.");
        }

        return new SanaeiPanelSnapshot
        {
            PanelBinaryFound = panelFound,
            PanelVersion = version,
            Support = support,
            XrayCoreVersion = xrayVersion,
            DbPath = WellKnown.SanaeiDbPath,
            DbReadable = dbReadable,
            Sqlite3Available = sqliteAvailable,
            TemplateKeyExists = templateRowCount == 1,
            TemplateKeyRowCount = templateRowCount,
            TemplateJson = template,
            Inbounds = inbounds,
            Detail = detail.Count == 0 ? "پنل شناسایی شد." : string.Join(Environment.NewLine, detail),
        };
    }

    private async Task<List<SanaeiInboundInfo>> ReadInboundsAsync(CancellationToken ct)
    {
        var json = (await _ssh.RunCommandAsync(
            SafeCommand.SqliteJsonQuery(WellKnown.SanaeiDbPath,
                "SELECT id, tag, port, protocol, enable, remark, settings FROM inbounds ORDER BY id;"),
            ct).ConfigureAwait(false)).Output.Trim();
        var result = new List<SanaeiInboundInfo>();
        if (string.IsNullOrWhiteSpace(json) || json == "[]")
        {
            return result;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonArray rows)
            {
                return result;
            }

            foreach (var row in rows.OfType<JsonObject>())
            {
                var settingsJson = row["settings"]?.ToString();
                var clients = 0;
                if (!string.IsNullOrWhiteSpace(settingsJson))
                {
                    try
                    {
                        if (JsonNode.Parse(settingsJson) is JsonObject s
                            && s["clients"] is JsonArray array)
                        {
                            clients = array.Count;
                        }
                    }
                    catch (JsonException)
                    {
                        // Foreign settings structure — count stays 0, row still listed.
                    }
                }

                result.Add(new SanaeiInboundInfo(
                    row["id"]?.GetValue<int>() ?? 0,
                    row["tag"]?.ToString() ?? string.Empty,
                    row["port"]?.GetValue<int>() ?? 0,
                    row["protocol"]?.ToString() ?? string.Empty,
                    row["enable"] is not null && row["enable"].GetValue<bool>(),
                    clients,
                    row["remark"]?.ToString(),
                    settingsJson));
            }
        }
        catch (JsonException ex)
        {
            Log.Warning(ex, "Panel inbound rows could not be parsed");
        }

        return result;
    }

    // ------------------------------------------------------------------ merge plan

    public Task<SanaeiMergePlan> BuildMergePlanAsync(SanaeiPanelSnapshot snapshot, CancellationToken ct)
    {
        var s = _settings.Current;
        var plan = SanaeiMerge.Merge(
            snapshot.TemplateJson ?? string.Empty,
            s.Integration.SelectedInboundTag ?? string.Empty,
            s.Integration.Domain,
            s.Integration.InternalHttpsPort);
        return Task.FromResult(plan);
    }

    public async Task<ValidationOutcome> ValidateCandidateAsync(SanaeiPanelSnapshot snapshot, SanaeiMergePlan plan, CancellationToken ct)
    {
        if (plan.Conflict is not null)
        {
            return ValidationOutcome.Fail(string.Empty, plan.Conflict);
        }

        // Reconstruct the full config exactly like the panel does
        // (template + DB inbounds) and test it with the panel's own xray.
        var candidate = SanaeiCandidateConfig.Build(plan.EffectiveTemplateJson, snapshot.Inbounds);
        await RunAsync(SafeCommand.MkdirP(WellKnown.RemoteBackupDir), ct).ConfigureAwait(false);
        var tempPath = WellKnown.RemoteBackupDir + "/candidate.json";
        EnsureWritable(tempPath);
        await _ssh.WriteTextFileAsync(tempPath, candidate, ct).ConfigureAwait(false);
        try
        {
            var test = await _ssh.RunCommandAsync(
                SafeCommand.ValidateConfig(_settings.Current.Vps.XrayBinaryPath, tempPath), ct).ConfigureAwait(false);
            return test.IsSuccess
                ? ValidationOutcome.Ok(test.Output.Trim())
                : ValidationOutcome.Fail(test.Output.Trim(), test.Error);
        }
        finally
        {
            await TryRunAsync(SafeCommand.RemoveFile(tempPath), ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ apply

    public async Task<SanaeiApplyResult> ApplyAsync(
        SanaeiPanelSnapshot snapshot,
        SanaeiMergePlan plan,
        bool restartConfirmed,
        CancellationToken ct)
    {
        if (plan.Conflict is not null)
        {
            return new SanaeiApplyResult(false, plan.Conflict, null, false, null);
        }

        if (!snapshot.ChangesAllowed)
        {
            return new SanaeiApplyResult(false,
                "پنل در وضعیتی نیست که تغییر مجاز باشد (نسخه/ساختار/ابزار).",
                snapshot.Detail, false, null);
        }

        if (!plan.NeedsChanges)
        {
            return new SanaeiApplyResult(true, null,
                "تغییر از قبل اعمال شده است (اجرای مجدد بدون ایجاد مورد تکراری).", false, null);
        }

        if (!restartConfirmed)
        {
            // A restart of the shared panel service is mandatory to apply the
            // template — it must never happen without the user's approval.
            return new SanaeiApplyResult(false,
                "بازراه‌اندازی سرویس x-ui بدون تأیید صریح شما انجام نمی‌شود.", null, false, null);
        }

        var backupDir = WellKnown.RemoteBackupDir;
        await RunAsync(SafeCommand.MkdirP(backupDir), ct).ConfigureAwait(false);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var dbBackupPath = $"{backupDir}/sanaei-{stamp}.db";
        var scriptPath = $"{backupDir}/apply-{stamp}.sql";

        var log = new List<string>();
        try
        {
            // 1. WAL-safe online backup through the SQLite Backup API.
            await RunAsync(SafeCommand.SqliteBackup(WellKnown.SanaeiDbPath, dbBackupPath), ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.Chmod("600", dbBackupPath), ct).ConfigureAwait(false);
            log.Add("پشتیبان SQLite (Backup API) تهیه شد: " + dbBackupPath);

            // 2. Transactional update of EXACTLY the template row.
            var sql = BuildUpdateScript(WellKnown.SanaeiXrayTemplateKey, plan.NewTemplateJson!);
            EnsureWritable(scriptPath);
            await _ssh.WriteTextFileAsync(scriptPath, sql, ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.SqliteExecuteScript(WellKnown.SanaeiDbPath, scriptPath), ct).ConfigureAwait(false);
            log.Add("رکورد xrayTemplateConfig در تراکنش به‌روزرسانی شد (فقط همان رکورد).");

            // 3. Read back and verify the merge is idempotent now.
            var verify = await ReadTemplateAsync(ct).ConfigureAwait(false);
            var verifyPlan = SanaeiMerge.Merge(
                verify ?? string.Empty,
                _settings.Current.Integration.SelectedInboundTag ?? string.Empty,
                _settings.Current.Integration.Domain,
                _settings.Current.Integration.InternalHttpsPort);
            if (verifyPlan.Conflict is not null || verifyPlan.NeedsChanges)
            {
                throw new InvalidOperationException(
                    "بازخوانی پس از اعمال، تغییر موردنظر را تأیید نکرد: "
                    + (verifyPlan.Conflict ?? verifyPlan.Changes.FirstOrDefault()));
            }

            log.Add("بازخوانی قالب پس از اعمال تأیید شد.");

            // 4. Controlled restart of the panel (user already confirmed).
            await RunAsync(SafeCommand.SystemctlAction(WellKnown.SanaeiServiceName, "restart"), ct).ConfigureAwait(false);
            log.Add("سرویس x-ui بازراه‌اندازی شد (با تأیید شما).");

            // 5. Post-restart verification: service active + regenerated config
            //    actually carries our outbound (read-only grep).
            var active = await WaitForServiceActiveAsync(WellKnown.SanaeiServiceName, attempts: 10, ct).ConfigureAwait(false);
            if (active != "active")
            {
                throw new InvalidOperationException("سرویس x-ui پس از راه‌اندازی مجدد فعال نشد (وضعیت: " + active + ").");
            }

            var generated = await _ssh.ReadTextFileAsync(WellKnown.SanaeiGeneratedConfigPath, ct).ConfigureAwait(false);
            if (generated is null || !generated.Contains(WellKnown.SanaeiOutboundTag, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "کانفیگ تولیدشده پنل هنوز Outbound محصول را ندارد؛ پایدارسازی احتمالاً به دلیل نسخه پشتیبان‌نشده رد شد.");
            }

            log.Add("سرویس فعال است و کانفیگ تولیدی پنل شامل Outbound «" + WellKnown.SanaeiOutboundTag + "» است.");
            await TryRunAsync(SafeCommand.RemoveFile(scriptPath), ct).ConfigureAwait(false);

            return new SanaeiApplyResult(true, null, string.Join(Environment.NewLine, log), false, dbBackupPath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Sanaei integration apply failed; rolling the template back");
            var rollback = await RestoreTemplateFromBackupAsync(dbBackupPath, ct).ConfigureAwait(false);
            return new SanaeiApplyResult(
                false,
                ex.Message,
                string.Join(Environment.NewLine, log),
                rollback.Success,
                rollback.RollbackReport ?? rollback.Error);
        }
    }

    public Task<SanaeiApplyResult> RollbackAsync(string backupRemotePath, CancellationToken ct)
        => RestoreTemplateFromBackupAsync(backupRemotePath, ct);

    /// <summary>Restores ONLY the template value from the backup DB (everything else untouched).</summary>
    private async Task<SanaeiApplyResult> RestoreTemplateFromBackupAsync(string backupRemotePath, CancellationToken ct)
    {
        try
        {
            var template = await ReadTemplateFromDbAsync(backupRemotePath, ct).ConfigureAwait(false);
            if (template is null)
            {
                return new SanaeiApplyResult(false, "قالب در فایل پشتیبان یافت نشد.", null, false, null);
            }

            var scriptPath = $"{WellKnown.RemoteBackupDir}/restore-{DateTime.UtcNow:yyyyMMdd-HHmmss}.sql";
            EnsureWritable(scriptPath);
            await RunAsync(SafeCommand.MkdirP(WellKnown.RemoteBackupDir), ct).ConfigureAwait(false);
            var sql = BuildUpdateScript(WellKnown.SanaeiXrayTemplateKey, template);
            await _ssh.WriteTextFileAsync(scriptPath, sql, ct).ConfigureAwait(false);
            await RunAsync(SafeCommand.SqliteExecuteScript(WellKnown.SanaeiDbPath, scriptPath), ct).ConfigureAwait(false);
            await TryRunAsync(SafeCommand.RemoveFile(scriptPath), ct).ConfigureAwait(false);

            // Service state is re-checked but NOT restarted on rollback
            // without the user's approval — a restart is disruptive; the value
            // is already restored and applies on the next panel-driven reload.
            var active = (await _ssh.RunCommandAsync(
                SafeCommand.SystemctlIsActive(WellKnown.SanaeiServiceName), ct).ConfigureAwait(false)).Output.Trim();

            return new SanaeiApplyResult(true, null,
                "مقدار xrayTemplateConfig از پشتیبان بازگردانی شد. وضعیت فعلی سرویس x-ui: " + active
                + " (بازراه‌اندازی با تأیید شما انجام می‌شود).", true, null);
        }
        catch (Exception ex)
        {
            // Rollback failure is reported as a failure — never claimed as success.
            return new SanaeiApplyResult(false, "بازگردانی ناموفق بود: " + ex.Message, null, false, ex.Message);
        }
    }

    public async Task<ServiceSnapshot> GetPanelServiceStatusAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return ServiceSnapshot.Unknown(ManagedServiceKind.SanaeiPanel);
        }

        var active = (await _ssh.RunCommandAsync(
            SafeCommand.SystemctlIsActive(WellKnown.SanaeiServiceName), ct).ConfigureAwait(false)).Output.Trim();
        var statusText = (await _ssh.RunCommandAsync(
            SafeCommand.SystemctlStatusBrief(WellKnown.SanaeiServiceName), ct).ConfigureAwait(false)).Output.Trim();
        var journal = (await _ssh.RunCommandAsync(
            SafeCommand.JournalTail(WellKnown.SanaeiServiceName, 50), ct).ConfigureAwait(false)).Output.Trim();

        var state = active switch
        {
            "active" => ServiceState.Running,
            "inactive" or "deactivating" => ServiceState.Stopped,
            "failed" => ServiceState.Failed,
            _ => ServiceState.Unknown,
        };

        return new ServiceSnapshot
        {
            Kind = ManagedServiceKind.SanaeiPanel,
            State = state,
            Description = "پنل سنایی (x-ui) — تنها با تأیید شما بازراه‌اندازی می‌شود",
            StatusText = statusText,
            RecentLog = journal,
        };
    }

    // ------------------------------------------------------------------ helpers

    private async Task<string?> ReadTemplateAsync(CancellationToken ct)
        => await ReadTemplateFromDbAsync(WellKnown.SanaeiDbPath, ct).ConfigureAwait(false);

    private async Task<string?> ReadTemplateFromDbAsync(string dbPath, CancellationToken ct)
    {
        var json = (await _ssh.RunCommandAsync(
            SafeCommand.SqliteJsonQuery(dbPath,
                $"SELECT value FROM settings WHERE key='{WellKnown.SanaeiXrayTemplateKey}';"),
            ct).ConfigureAwait(false)).Output.Trim();
        var value = ExtractSqliteJsonValue(json);
        return IsParsableJson(value) ? value : null;
    }

    /// <summary>SQL script: one transaction, one row, one column — nothing else.</summary>
    internal static string BuildUpdateScript(string key, string templateJson)
    {
        var escaped = templateJson.Replace("'", "''", StringComparison.Ordinal);
        return $"""
                BEGIN IMMEDIATE;
                UPDATE settings SET value='{escaped}' WHERE key='{key}';
                COMMIT;
                """;
    }

    /// <summary>sqlite3 -json wraps the value in a JSON object; unwrap it.</summary>
    internal static string? ExtractSqliteJsonValue(string sqliteJsonOutput)
    {
        if (string.IsNullOrWhiteSpace(sqliteJsonOutput))
        {
            return null;
        }

        try
        {
            // sqlite3 -json wraps rows in an ARRAY: [{"value": "..."}].
            switch (JsonNode.Parse(sqliteJsonOutput))
            {
                case JsonObject wrapper when wrapper.TryGetPropertyValue("value", out var value):
                    return value?.ToString();
                case JsonArray { Count: > 0 } rows when rows[0] is JsonObject first
                    && first.TryGetPropertyValue("value", out var rowValue):
                    return rowValue?.ToString();
            }
        }
        catch (JsonException)
        {
            // Older sqlite without -json support returns the raw value.
            return sqliteJsonOutput;
        }

        return null;
    }

    private async Task<string> WaitForServiceActiveAsync(string service, int attempts, CancellationToken ct)
    {
        var last = string.Empty;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }

            last = (await _ssh.RunCommandAsync(
                SafeCommand.SystemctlIsActive(service), ct).ConfigureAwait(false)).Output.Trim();
            if (last == "active")
            {
                return "active";
            }
        }

        return last;
    }

    [GeneratedRegex(@"(\d+)\.(\d+)\.(\d+)")]
    private static partial Regex VersionRegex();

    internal static string? ParseVersionToken(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var match = VersionRegex().Match(output);
        return match.Success ? match.Value : null;
    }

    internal static int ParseInt(string output)
        => int.TryParse(output.Trim(), out var value) ? value : 0;

    private static string FirstVersionLine(string output)
    {
        var line = output.Split('\n', 2)[0].Trim();
        return line.Length > 48 ? line[..48] : line;
    }

    private static bool IsParsableJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var _ = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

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
