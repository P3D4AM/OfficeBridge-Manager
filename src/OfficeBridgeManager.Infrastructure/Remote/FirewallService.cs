using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using Serilog;

namespace OfficeBridgeManager.Infrastructure.Remote;

/// <summary>
/// Safe firewall management for exactly ONE purpose: public TCP/443 must not
/// be reachable from the internet (IPv4 AND IPv6), while port 80 stays open
/// for ACME HTTP-01 renewal and every other port (SSH, VLESS, IPsec, portal)
/// stays untouched.
///
/// Rules of engagement:
///  - only iptables/ip6tables + netfilter-persistent are written to in v0.2.0;
///  - ufw / firewalld / nftables / ambiguous layering ⇒ operation is refused;
///  - no flushing (-F), no policy changes, no foreign rule is ever touched;
///  - our exact rule is added with an identifying comment (idempotent);
///  - live rules are dumped before and after, and compared;
///  - persistence goes through netfilter-persistent and is verified by
///    reading rules.v4 / rules.v6 back;
///  - rollback removes exactly our rule and re-persists.
/// </summary>
public sealed class FirewallService : IFirewallService
{
    private readonly ISshService _ssh;
    private readonly ISettingsService _settings;

    public FirewallService(ISshService ssh, ISettingsService settings)
    {
        _ssh = ssh;
        _settings = settings;
    }

    // ------------------------------------------------------------------ detection

    public async Task<FirewallBackendStatus> DetectBackendsAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return new FirewallBackendStatus(FirewallBackend.None, false, false, false, "اتصال SSH برقرار نیست.");
        }

        var probe = (await _ssh.RunCommandAsync(SafeCommand.FirewallBackendProbe(), ct).ConfigureAwait(false)).Output;
        var iptablesPresent = !probe.Contains("IPTABLES_ABSENT", StringComparison.Ordinal);
        var ip6tablesPresent = !probe.Contains("IP6TABLES_ABSENT", StringComparison.Ordinal);
        var persistencePresent = !probe.Contains("NETFILTER_PERSISTENT_ABSENT", StringComparison.Ordinal);
        var ufwActive = probe.Contains("Status: active", StringComparison.OrdinalIgnoreCase);
        var firewalldActive = probe.Contains("running", StringComparison.Ordinal) && probe.Contains("firewall-cmd", StringComparison.Ordinal);
        var nftRulesetPresent = !probe.Contains("NFT_ABSENT", StringComparison.Ordinal)
                               && probe.Contains("table", StringComparison.Ordinal);

        var backend = FirewallPlan.ClassifyBackend(
            iptablesPresent, persistencePresent: persistencePresent,
            ufwActive: ufwActive, firewalldActive: firewalldActive, nftRulesetPresent: nftRulesetPresent,
            ip6tablesPresent: ip6tablesPresent);

        var detail = backend switch
        {
            FirewallBackend.IptablesWithPersistence =>
                "iptables + netfilter-persistent شناسایی شد (تنها Backend قابل تغییر در این نسخه).",
            FirewallBackend.UfwActive =>
                "ufw فعال است؛ برای جلوگیری از تعارض، تغییر مستقیم iptables متوقف شد.",
            FirewallBackend.FirewalldActive =>
                "firewalld فعال است؛ عملیات فایروال متوقف شد.",
            FirewallBackend.NftablesActive =>
                "قوانین nftables موجود است؛ عملیات فایروال متوقف شد.",
            FirewallBackend.IptablesWithoutPersistence =>
                "iptables هست اما ابزار Persistency (netfilter-persistent) موجود نیست؛ تغییر بدون ذخیره دائمی حاصل نمی‌شود.",
            FirewallBackend.Ambiguous =>
                "چند لایه مدیریت فایروال همزمان فعال است؛ عملیات متوقف و گزارش شد.",
            _ => "هیچ ابزار فایروال قابل شناسایی نیست.",
        };

        return new FirewallBackendStatus(backend, iptablesPresent, ip6tablesPresent, persistencePresent, detail);
    }

    // ------------------------------------------------------------------ state

    public async Task<FirewallRuleState> GetRuleStateAsync(CancellationToken ct)
    {
        var v4 = await CheckRuleAsync(ipv6: false, ct).ConfigureAwait(false);
        var v6 = await CheckRuleAsync(ipv6: true, ct).ConfigureAwait(false);
        var persistedV4 = (await _ssh.RunCommandAsync(SafeCommand.ReadPersistedRules(ipv6: false), ct).ConfigureAwait(false))
            .Output.Contains(WellKnown.FirewallRuleComment, StringComparison.Ordinal);
        var persistedV6 = (await _ssh.RunCommandAsync(SafeCommand.ReadPersistedRules(ipv6: true), ct).ConfigureAwait(false))
            .Output.Contains(WellKnown.FirewallRuleComment, StringComparison.Ordinal);
        return new FirewallRuleState(v4, v6, persistedV4, persistedV6);
    }

    private async Task<bool> CheckRuleAsync(bool ipv6, CancellationToken ct)
    {
        var result = await _ssh.RunCommandAsync(
            SafeCommand.IptablesCheckRule(ipv6, "INPUT", FirewallPlan.RuleSpec(ipv6)), ct).ConfigureAwait(false);
        return result.IsSuccess;
    }

    // ------------------------------------------------------------------ apply

    public async Task<FirewallApplyResult> ApplyBlock443Async(bool dryRun, CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return FirewallApplyResult.Refused("اتصال SSH برقرار نیست.");
        }

        var backend = await DetectBackendsAsync(ct).ConfigureAwait(false);
        if (backend.Detected != FirewallBackend.IptablesWithPersistence)
        {
            return FirewallApplyResult.Refused(
                "تنها حالت iptables + netfilter-persistent در این نسخه قابل تغییر است. " + backend.Detail);
        }

        if (dryRun)
        {
            var preview = string.Join(Environment.NewLine, FirewallPlan.PreviewCommands());
            return new FirewallApplyResult(true, null,
                "Dry Run — فرمان‌هایی که اجرا می‌شوند:" + Environment.NewLine + preview
                + Environment.NewLine + "هیچ Rule موجودی Flush یا حذف نمی‌شود؛ فقط قاعده اختصاصی مسدودسازی 443 اضافه و ذخیره می‌شود.",
                false, null);
        }

        var log = new List<string>();
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var backupDir = WellKnown.RemoteBackupDir;

        try
        {
            await RunAsync(SafeCommand.MkdirP(backupDir), ct).ConfigureAwait(false);

            // 1. Dump the LIVE rules of both families (authoritative backup).
            var beforeV4 = (await _ssh.RunCommandAsync(SafeCommand.IptablesSave(ipv6: false), ct).ConfigureAwait(false)).Output;
            var beforeV6 = (await _ssh.RunCommandAsync(SafeCommand.IptablesSave(ipv6: true), ct).ConfigureAwait(false)).Output;
            EnsureWritable($"{backupDir}/iptables-before-{stamp}.rules");
            await _ssh.WriteTextFileAsync($"{backupDir}/iptables-before-{stamp}.rules", beforeV4, ct).ConfigureAwait(false);
            await _ssh.WriteTextFileAsync($"{backupDir}/ip6tables-before-{stamp}.rules", beforeV6, ct).ConfigureAwait(false);
            log.Add("نسخه پشتیبان قوانین زنده IPv4/IPv6 (iptables-save / ip6tables-save) تهیه شد.");

            // 2. Idempotent insert of our exact rule (never flush, never policy).
            if (await CheckRuleAsync(ipv6: false, ct).ConfigureAwait(false))
            {
                log.Add("قاعده IPv4 از قبل موجود بود (اجرای مجدد بدون مورد تکراری).");
            }
            else
            {
                await RunAsync(SafeCommand.IptablesInsertRule(ipv6: false, "INPUT", 1, FirewallPlan.RuleSpec(ipv6: false)), ct).ConfigureAwait(false);
                log.Add("قاعده مسدودسازی TCP/443 در IPv4 در ابتدای INPUT اضافه شد.");
            }

            if (await CheckRuleAsync(ipv6: true, ct).ConfigureAwait(false))
            {
                log.Add("قاعده IPv6 از قبل موجود بود (اجرای مجدد بدون مورد تکراری).");
            }
            else
            {
                await RunAsync(SafeCommand.IptablesInsertRule(ipv6: true, "INPUT", 1, FirewallPlan.RuleSpec(ipv6: true)), ct).ConfigureAwait(false);
                log.Add("قاعده مسدودسازی TCP/443 در IPv6 در ابتدای INPUT اضافه شد.");
            }

            // 3. Compare the live rules with the pre-change dump.
            var afterV4 = (await _ssh.RunCommandAsync(SafeCommand.IptablesSave(ipv6: false), ct).ConfigureAwait(false)).Output;
            var afterV6 = (await _ssh.RunCommandAsync(SafeCommand.IptablesSave(ipv6: true), ct).ConfigureAwait(false)).Output;
            if (afterV4.Split('\n').Length < beforeV4.Split('\n').Length
                || afterV6.Split('\n').Length < beforeV6.Split('\n').Length)
            {
                throw new InvalidOperationException(
                    "قوانین زنده پس از تغییر کمتر از قبل شده‌اند — قوانین موجودی حذف شده‌اند؛ عملیات متوقف و بازگردانی می‌شود.");
            }

            log.Add("قوانین کامل مجدداً خوانده و با نسخه قبل مقایسه شد (فقط افزودنی، بدون حذف).");

            // 4. Persist with the distribution tool and verify on disk.
            var save = await _ssh.RunCommandAsync(SafeCommand.NetfilterPersistentSave(), ct).ConfigureAwait(false);
            if (!save.IsSuccess)
            {
                throw new InvalidOperationException("netfilter-persistent save ناموفق بود: " + (save.Output + save.Error).Trim());
            }

            var persistedV4 = (await _ssh.RunCommandAsync(SafeCommand.ReadPersistedRules(ipv6: false), ct).ConfigureAwait(false)).Output;
            var persistedV6 = (await _ssh.RunCommandAsync(SafeCommand.ReadPersistedRules(ipv6: true), ct).ConfigureAwait(false)).Output;
            if (!persistedV4.Contains(WellKnown.FirewallRuleComment, StringComparison.Ordinal)
                || !persistedV6.Contains(WellKnown.FirewallRuleComment, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "قاعده پس از ذخیره در فایل‌های پایدار (rules.v4/rules.v6) تأیید نشد.");
            }

            log.Add("قوانین با netfilter-persistent ذخیره و در rules.v4/rules.v6 تأیید شدند.");
            log.Add("پورت 80 و سایر پورت‌ها دست‌نخورده باقی مانده‌اند.");

            return new FirewallApplyResult(true, null, string.Join(Environment.NewLine, log), false,
                $"{backupDir}/iptables-before-{stamp}.rules");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Firewall apply failed; rolling back");
            var rollback = await RollbackAsync(ct).ConfigureAwait(false);
            return new FirewallApplyResult(false, ex.Message, string.Join(Environment.NewLine, log),
                rollback.Success, rollback.Detail ?? rollback.Error);
        }
    }

    public async Task<FirewallApplyResult> RollbackAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return FirewallApplyResult.Refused("اتصال SSH برقرار نیست.");
        }

        var log = new List<string>();
        try
        {
            foreach (var ipv6 in new[] { false, true })
            {
                if (await CheckRuleAsync(ipv6, ct).ConfigureAwait(false))
                {
                    await RunAsync(SafeCommand.IptablesDeleteRule(ipv6, "INPUT", FirewallPlan.RuleSpec(ipv6)), ct).ConfigureAwait(false);
                    log.Add(ipv6 ? "قاعده IPv6 حذف شد." : "قاعده IPv4 حذف شد.");
                }
                else
                {
                    log.Add(ipv6 ? "قاعده IPv6 موجود نبود." : "قاعده IPv4 موجود نبود.");
                }
            }

            // The live rules are the rollback target; persistence is re-saved
            // best-effort and verified — a failing save is reported loudly but
            // does not downgrade the already-restored live state.
            var save = await _ssh.RunCommandAsync(SafeCommand.NetfilterPersistentSave(), ct).ConfigureAwait(false);
            if (await CheckRuleAsync(ipv6: false, ct).ConfigureAwait(false)
                || await CheckRuleAsync(ipv6: true, ct).ConfigureAwait(false))
            {
                throw new InvalidOperationException("قاعده پس از حذف همچنان موجود است.");
            }

            if (!save.IsSuccess)
            {
                log.Add("هشدار: ذخیره‌سازی دائمی پس از حذف ناموفق بود ("
                    + (save.Output + save.Error).Trim() + ")؛ قوانین زنده حذف شده‌اند اما فایل پایدار را بررسی کنید.");
            }
            else
            {
                log.Add("قوانین دائمی مجدداً ذخیره شدند؛ فقط قواعد اختصاصی محصول حذف شدند.");
            }

            var report = string.Join(Environment.NewLine, log);
            return new FirewallApplyResult(true, null, report, true, report);
        }
        catch (Exception ex)
        {
            return new FirewallApplyResult(false, "بازگردانی فایروال ناموفق بود: " + ex.Message, null, false, ex.Message);
        }
    }

    // ------------------------------------------------------------------ helpers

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

    private void EnsureWritable(string remotePath)
    {
        var policy = PathPolicy.CheckAccess(remotePath, FileAccessIntent.Write, _settings.Current.Vps);
        if (!policy.Allowed)
        {
            throw new InvalidOperationException("سیاست مسیر رد شد: " + policy.Reason);
        }
    }
}
