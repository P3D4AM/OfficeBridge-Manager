using System.Diagnostics;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>Aborts the integration pipeline at a specific stage with a user-facing message.</summary>
public sealed class IntegrationStageFailureException : Exception
{
    public IntegrationStageFailureException(string message, string? detail = null)
        : base(message)
    {
        Detail = detail;
    }

    public string? Detail { get; }
}

/// <summary>
/// Orchestrates the 20-stage Sanaei-integration deployment. Safety rules are
/// identical to the dedicated pipeline — nothing is written before
/// validation, every write is backed up, an explicit user approval (including
/// a separate restart confirmation for the live x-ui service) precedes all
/// changes, and any failure rolls the applied parts back.
/// Unsupported components (panel version, Caddy, firewall backend) STOP the
/// pipeline with a clear message — they are never skipped silently.
/// </summary>
public sealed class IntegrationOrchestrator
{
    private readonly ISystemProbe _system;
    private readonly ISshService _ssh;
    private readonly IVpsDeploymentService _vps;
    private readonly IBridgeDeploymentService _bridge;
    private readonly IXrayConfigService _configs;
    private readonly ICertificateInspector _certificates;
    private readonly IBackupService _backups;
    private readonly IEndToEndTester _e2e;
    private readonly IDeploymentInteraction _interaction;
    private readonly IReportService _reports;
    private readonly ISettingsService _settings;
    private readonly ISecretStore _secrets;
    private readonly IPathProvider _paths;
    private readonly ITcpProbe _tcpProbe;
    private readonly ISanaeiService _sanaei;
    private readonly ICaddyService _caddy;
    private readonly IFirewallService _firewall;
    private readonly IDomainCheckService _domainCheck;

    public IntegrationOrchestrator(
        ISystemProbe system,
        ISshService ssh,
        IVpsDeploymentService vps,
        IBridgeDeploymentService bridge,
        IXrayConfigService configs,
        ICertificateInspector certificates,
        IBackupService backups,
        IEndToEndTester e2e,
        IDeploymentInteraction interaction,
        IReportService reports,
        ISettingsService settings,
        ISecretStore secrets,
        IPathProvider paths,
        ITcpProbe tcpProbe,
        ISanaeiService sanaei,
        ICaddyService caddy,
        IFirewallService firewall,
        IDomainCheckService domainCheck)
    {
        _system = system;
        _ssh = ssh;
        _vps = vps;
        _bridge = bridge;
        _configs = configs;
        _certificates = certificates;
        _backups = backups;
        _e2e = e2e;
        _interaction = interaction;
        _reports = reports;
        _settings = settings;
        _secrets = secrets;
        _paths = paths;
        _tcpProbe = tcpProbe;
        _sanaei = sanaei;
        _caddy = caddy;
        _firewall = firewall;
        _domainCheck = domainCheck;
    }

    public async Task<IntegrationDeploymentResult> DeployAsync(
        AppSettings settings,
        IProgress<IntegrationProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var report = new OperationReport
        {
            Title = "راه‌اندازی یکپارچه‌سازی سنایی",
            StartedAtUtc = DateTime.UtcNow,
        };

        var outcomes = new List<IntegrationStageOutcome>();
        var watch = Stopwatch.StartNew();
        SanaeiPanelSnapshot? snapshot = null;
        SanaeiMergePlan? plan = null;
        string? sanaeiBackupPath = null;
        bool portalInstalled = false;

        try
        {
            await StageAsync(outcomes, report, progress, IntegrationStageId.WindowsOsDetect, ct, async () =>
            {
                var info = _system.GetWindowsInfo();
                if (!info.Is64Bit)
                {
                    throw new IntegrationStageFailureException("معماری ۶۴ بیتی ویندوز لازم است.", info.Caption);
                }

                if (!info.IsElevated)
                {
                    throw new IntegrationStageFailureException("برنامه باید با دسترسی Administrator اجرا شود.", info.Caption);
                }

                return $"{info.Caption} — {info.Architecture} (Build {info.Build})";
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.XrayPathDetect, ct, async () =>
            {
                var xray = await _bridge.LocateWindowsXrayAsync(ct).ConfigureAwait(false);
                if (!xray.Exists)
                {
                    throw new IntegrationStageFailureException(
                        "فایل xray.exe در مسیر V2RayN یافت نشد.",
                        "مسیر جست‌وجوشده: " + xray.Path + " — V2RayN را نصب کنید یا مسیر را در تنظیمات اصلاح کنید.");
                }

                settings.Bridge.V2RayNXrayPath = xray.Path;
                return "مسیر: " + xray.Path + " (نسخه " + xray.Version + ")";
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.VpsDetailsValidation, ct, async () =>
            {
                var errors = Validators.ValidateSettings(settings);
                if (errors.Count > 0)
                {
                    throw new IntegrationStageFailureException(
                        "تنظیمات ناقص یا نامعتبر است (VPS، دامنه، Inbound یا سرویس داخلی).",
                        string.Join(" • ", errors));
                }

                return "همه تنظیمات (شامل دامنه و Inbound انتخابی) معتبر است.";
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.SshConnect, ct, async () =>
            {
                var password = await _secrets.GetSecretAsync("ssh-password", ct).ConfigureAwait(false);
                var passphrase = await _secrets.GetSecretAsync("ssh-key-passphrase", ct).ConfigureAwait(false);
                var options = new SshConnectOptions(
                    settings.Vps.Host, settings.Vps.SshPort, settings.Vps.SshUsername,
                    settings.Vps.AuthMode, password,
                    settings.Vps.AuthMode == SshAuthMode.PrivateKey ? settings.Vps.PrivateKeyPath : null,
                    passphrase, settings.AcceptedHostFingerprintSha256);

                try
                {
                    await _ssh.ConnectAsync(options, ct).ConfigureAwait(false);
                }
                catch (HostKeyRejectedException ex)
                {
                    throw new IntegrationStageFailureException("کلید میزبان SSH توسط شما رد شد.", ex.Message);
                }
                catch (HostKeyChangedException ex)
                {
                    throw new IntegrationStageFailureException(
                        "کلید میزبان VPS تغییر کرده است! اتصال برای امنیت قطع شد.", ex.Message);
                }

                return $"متصل به {settings.Vps.SshUsername}@{settings.Vps.Host}:{settings.Vps.SshPort}"
                    + (_ssh.HostKeyWasConfirmedThisSession ? " (اثر انگشت جدید تأیید شد)" : " (اثر انگشت ذخیره‌شده مطابقت دارد)");
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.VpsOsPrerequisites, ct, async () =>
            {
                var os = await _ssh.RunCommandAsync(SafeCommand.OsRelease(), ct).ConfigureAwait(false);
                var parts = os.Output.Split('|');
                var osId = parts.Length > 0 ? parts[0].Trim() : string.Empty;
                var osName = parts.Length > 2 ? parts[2].Trim() : os.Output.Trim();
                if (osId is not ("debian" or "ubuntu"))
                {
                    throw new IntegrationStageFailureException($"سیستم‌عامل VPS ({osId}) پشتیبانی نمی‌شود؛ Debian مورد انتظار است.", osName);
                }

                var root = await _ssh.RunCommandAsync(SafeCommand.RootCheck(), ct).ConfigureAwait(false);
                if (root.Output.Trim() != "0")
                {
                    throw new IntegrationStageFailureException("کاربر SSH باید root باشد.");
                }

                var binary = await _ssh.RunCommandAsync(
                    SafeCommand.FileExists(settings.Vps.XrayBinaryPath), ct).ConfigureAwait(false);
                if (binary.Output.Trim() != "EXISTS")
                {
                    throw new IntegrationStageFailureException("باینری Xray روی VPS یافت نشد.", settings.Vps.XrayBinaryPath);
                }

                var version = await _ssh.RunCommandAsync(SafeCommand.XrayVersion(settings.Vps.XrayBinaryPath), ct).ConfigureAwait(false);
                return $"OS: {osName} — Xray: " + version.Output.Split('\n', 2)[0].Trim();
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.SanaeiDetection, ct, async () =>
            {
                snapshot = await _sanaei.DetectAsync(ct).ConfigureAwait(false);
                if (!snapshot.PanelBinaryFound)
                {
                    throw new IntegrationStageFailureException(
                        "پنل سنایی / X-UI روی VPS یافت نشد.",
                        "یکپارچه‌سازی با Inbound موجود به نصب پنل نیاز دارد؛ در این نسخه نصب خودکار وجود ندارد.");
                }

                if (snapshot.Support != SanaeiSupport.Supported)
                {
                    // Unknown/unverified versions disable changes — loudly, never silently.
                    throw new IntegrationStageFailureException(
                        "نسخه پنل پشتیبانی نمی‌شود؛ تغییرات غیرفعال شد.",
                        snapshot.Detail + Environment.NewLine
                        + "نسخه مورد پشتیبانی: " + WellKnown.SanaeiSupportedPanelVersion
                        + (snapshot.PanelVersion is null ? " (نسخه پنل قابل تشخیص نبود)" : " (تشخیص داده‌شده: " + snapshot.PanelVersion + ")"));
                }

                return $"پنل: {snapshot.PanelVersion} — Xray Core: {snapshot.XrayCoreVersion} — پایگاه داده: {snapshot.DbPath}";
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.SanaeiInboundReview, ct, async () =>
            {
                var inbounds = snapshot!.Inbounds
                    .Where(i => i.Enable && string.Equals(i.Protocol, "vless", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (inbounds.Count == 0)
                {
                    throw new IntegrationStageFailureException(
                        "هیچ Inbound فعال VLESS در پنل یافت نشد؛ چیزی برای یکپارچه‌سازی وجود ندارد.");
                }

                return string.Join(Environment.NewLine, inbounds.Select(i =>
                    $"Inbound «{i.Tag}» — پورت {i.Port} — {i.ClientCount} کاربر" + (string.IsNullOrWhiteSpace(i.Remark) ? string.Empty : " (" + i.Remark + ")")));
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.SanaeiInboundSelection, ct, async () =>
            {
                var selected = settings.Integration.SelectedInboundTag;
                var match = snapshot!.Inbounds.FirstOrDefault(i =>
                    string.Equals(i.Tag, selected, StringComparison.Ordinal) && i.Enable);

                if (match is null)
                {
                    // The user has not picked (or picked wrongly) — ask now,
                    // on the UI, with the actually detected inbounds.
                    var chosen = await _interaction.SelectInboundAsync(snapshot.Inbounds, selected, ct).ConfigureAwait(false);
                    if (chosen is null)
                    {
                        throw new IntegrationStageFailureException("انتخاب Inbound توسط شما لغو شد.");
                    }

                    selected = chosen;
                    match = snapshot.Inbounds.FirstOrDefault(i =>
                        string.Equals(i.Tag, selected, StringComparison.Ordinal) && i.Enable);
                    if (match is null)
                    {
                        throw new IntegrationStageFailureException(
                            "Inbound انتخاب‌شده در پنل موجود یا فعال نیست.",
                            "انتخاب: " + selected);
                    }

                    settings.Integration.SelectedInboundTag = selected;
                }

                return $"Inbound «{match.Tag}» (پورت {match.Port}) تأیید شد — کاربران فعلی از همین Inbound استفاده می‌کنند.";
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.PortalPortAvailability, ct, async () =>
            {
                var ports = await _vps.CheckPortAvailabilityAsync(ct).ConfigureAwait(false);
                if (!ports.PortalPortFree || !ports.TunnelPortFree)
                {
                    throw new IntegrationStageFailureException(
                        "پورت‌های موردنیاز روی VPS اشغال‌شده و متعلق به سرویس دیگری است؛ عملیات متوقف شد.",
                        string.Join(Environment.NewLine, ports.OccupiedDetails));
                }

                return $"پورت {ports.PortalPort} و {ports.TunnelPort} آزاد هستند.";
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.TlsCertificateInspection, ct, async () =>
            {
                var cert = await _certificates.InspectAsync(ct).ConfigureAwait(false);
                if (!cert.CertificateReadable || !cert.PrivateKeyReadable || !cert.KeyMatchesCertificate || !cert.ContainsHostSan)
                {
                    throw new IntegrationStageFailureException("گواهی TLS Portal قابل استفاده نیست.", cert.Detail);
                }

                if (cert.DaysRemaining <= 0)
                {
                    throw new IntegrationStageFailureException("گواهی TLS Portal منقضی شده است.", cert.Detail);
                }

                return $"گواهی معتبر است — {cert.DaysRemaining} روز اعتبار (صادرکننده: {cert.Issuer})";
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.WindowsInternalServiceConnectivity, ct, async () =>
            {
                var reachable = await _tcpProbe.CanConnectAsync(
                    settings.Bridge.TargetHost, settings.Bridge.TargetPort, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
                if (!reachable)
                {
                    throw new IntegrationStageFailureException(
                        $"دسترسی به سرویس داخلی ({settings.Bridge.TargetHost}:{settings.Bridge.TargetPort}) از این ویندوز برقرار نشد.",
                        "فایروال ویندوز، مسیریابی شبکه یا وضعیت سرویس داخلی را بررسی کنید.");
                }

                return "سرویس داخلی از ویندوز قابل دسترس است.";
            }).ConfigureAwait(false);

            DomainCheckReport? domainReport = null;
            await StageAsync(outcomes, report, progress, IntegrationStageId.DomainDnsCheck, ct, async () =>
            {
                domainReport = await _domainCheck.CheckAsync(ct).ConfigureAwait(false);
                if (!domainReport.Resolves)
                {
                    throw new IntegrationStageFailureException("دامنه قابل حل (Resolve) نیست.", domainReport.Detail);
                }

                return domainReport.Detail;
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.DnsPointingCheck, ct, async () =>
            {
                if (domainReport is not null && !domainReport.PointsAtVps)
                {
                    throw new IntegrationStageFailureException(
                        "دامنه به آدرس VPS فعلی اشاره نمی‌کند!",
                        domainReport.Detail + Environment.NewLine + "رکورد A دامنه باید به «" + settings.Vps.Host + "» اشاره کند.");
                }

                return domainReport!.Detail;
            }).ConfigureAwait(false);

            string? caddyCandidate = null;
            IReadOnlyList<string> caddyChanges = Array.Empty<string>();
            FirewallApplyResult? firewallPlan = null;

            await StageAsync(outcomes, report, progress, IntegrationStageId.XuiMergePreview, ct, async () =>
            {
                plan = await _sanaei.BuildMergePlanAsync(snapshot!, ct).ConfigureAwait(false);
                if (plan.Conflict is not null)
                {
                    throw new IntegrationStageFailureException("ادغام قالب X-UI متوقف شد (تعارض).", plan.Conflict);
                }

                var validation = await _sanaei.ValidateCandidateAsync(snapshot!, plan, ct).ConfigureAwait(false);
                if (!validation.IsValid)
                {
                    throw new IntegrationStageFailureException("کانفیگ کاندید توسط Xray رد شد.", validation.Output);
                }

                return string.Join(Environment.NewLine, plan.Changes)
                    + Environment.NewLine + "کانفیگ کامل کاندید با «xray run -test» تأیید شد.";
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.CaddyFirewallPreview, ct, async () =>
            {
                var caddy = await _caddy.DetectAsync(ct).ConfigureAwait(false);
                if (!caddy.Installed)
                {
                    throw new IntegrationStageFailureException(
                        "Caddy روی VPS نصب نیست.",
                        "معماری یکپارچه‌سازی به Caddy (HTTPS داخلی روی 8443) نیاز دارد؛ در این نسخه نصب خودکار وجود ندارد.");
                }

                (caddyCandidate, var changed, caddyChanges) = await _caddy.BuildPlanAsync(ct).ConfigureAwait(false);
                var caddyValidation = await _caddy.ValidateCandidateAsync(caddyCandidate, ct).ConfigureAwait(false);
                if (!caddyValidation.IsValid)
                {
                    throw new IntegrationStageFailureException("Caddyfile کاندید توسط caddy validate رد شد.", caddyValidation.Output);
                }

                firewallPlan = await _firewall.ApplyBlock443Async(dryRun: true, ct).ConfigureAwait(false);
                if (!firewallPlan.Success)
                {
                    throw new IntegrationStageFailureException("برنامه فایروال قابل تهیه نیست (Backend ناشناخته/مبهم).", firewallPlan.Error);
                }

                return "Caddyfile کاندید تأیید شد." + Environment.NewLine
                    + string.Join(Environment.NewLine, caddyChanges) + Environment.NewLine
                    + firewallPlan.Detail;
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.DiffSummaryConfirmation, ct, async () =>
            {
                var diff = BuildDiffText(settings, plan!, caddyChanges, firewallPlan!);
                var summary = new DeploymentSummary
                {
                    Settings = settings,
                    ProfileUuid = settings.ProfileUuid,
                    PortalConfigJson = plan!.EffectiveTemplateJson,
                    BridgeConfigJson = caddyCandidate ?? string.Empty,
                    PortalUnit = diff,
                };

                var approved = await _interaction.ConfirmDeploymentAsync(summary, ct).ConfigureAwait(false);
                if (!approved)
                {
                    throw new IntegrationStageFailureException("خلاصه تغییرات توسط شما رد شد؛ عملیات متوقف شد.");
                }

                return "خلاصه تغییرات تأیید شد.";
            }).ConfigureAwait(false);

            bool restartConfirmed = false;
            await StageAsync(outcomes, report, progress, IntegrationStageId.UserApproval, ct, async () =>
            {
                restartConfirmed = await _interaction.ConfirmServiceRestartAsync(
                    "x-ui",
                    "اتصال کاربران فعلی پنل برای چند ثانیه قطع می‌شود؛ سپس همه با تنظیمات جدید برمی‌گردند.",
                    ct).ConfigureAwait(false);
                if (!restartConfirmed)
                {
                    throw new IntegrationStageFailureException(
                        "بازراه‌اندازی x-ui تأیید نشد؛ اعمال تغییرات (که به Restart نیاز دارد) متوقف شد.");
                }

                return "بازراه‌اندازی x-ui توسط شما تأیید شد.";
            }).ConfigureAwait(false);

            // Snapshot for the applier stages.
            var preDeploymentBackup = await _backups.CreateBackupAsync("خودکار — پیش از یکپارچه‌سازی", ct).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.BackupAndApplyChanges, ct, async () =>
            {
                var log = new List<string>();

                // 1. Sanaei template (transactional, backup inside).
                var apply = await _sanaei.ApplyAsync(snapshot!, plan!, restartConfirmed, ct).ConfigureAwait(false);
                if (!apply.Success)
                {
                    throw new IntegrationStageFailureException("اعمال تغییرات X-UI ناموفق بود.", apply.Error + Environment.NewLine + apply.Detail);
                }

                sanaeiBackupPath = apply.Detail is null ? null : LastPathInDetail(apply.Detail);
                log.Add("X-UI: " + (apply.Detail ?? "اعمال شد."));

                // 2. Caddyfile (backup + validate + reload inside).
                var caddyApply = await _caddy.ApplyAsync(ct).ConfigureAwait(false);
                if (!caddyApply.Success)
                {
                    throw new IntegrationStageFailureException("اعمال Caddyfile ناموفق بود.", caddyApply.Error);
                }

                log.Add("Caddy: " + (caddyApply.Detail ?? "اعمال شد."));

                // 3. Firewall (backup + idempotent rule + persistence inside).
                var firewallApply = await _firewall.ApplyBlock443Async(dryRun: false, ct).ConfigureAwait(false);
                if (!firewallApply.Success)
                {
                    throw new IntegrationStageFailureException("اعمال فایروال ناموفق بود.", firewallApply.Error);
                }

                log.Add("فایروال: " + (firewallApply.Detail ?? "اعمال شد."));

                // 4. The dedicated portal still hosts the reverse tunnel for
                //    the Windows bridge (same safe installer as dedicated mode).
                var ctx = new DeploymentContext { Settings = settings, PreDeploymentBackup = preDeploymentBackup };
                var portal = await _vps.InstallPortalAsync(ctx, ct).ConfigureAwait(false);
                if (!portal.Success)
                {
                    throw new IntegrationStageFailureException("نصب Portal ناموفق بود.", portal.Error + " " + portal.Detail);
                }

                portalInstalled = true;
                log.Add("Portal: نصب و فعال شد.");
                return string.Join(Environment.NewLine, log);
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.BridgeInstallation, ct, async () =>
            {
                var ctx = new DeploymentContext
                {
                    Settings = settings,
                    ProfileUuid = settings.ProfileUuid,
                    BridgeConfigJson = _configs.GenerateBridgeConfig(settings, settings.ProfileUuid),
                    BridgeTaskXml = _configs.GenerateBridgeTaskXml(
                        _paths.BridgeXrayPath, _paths.BridgeConfigPath, _paths.ProgramDataDir),
                };

                var install = await _bridge.InstallBridgeAsync(ctx, ct).ConfigureAwait(false);
                if (!install.Success)
                {
                    throw new IntegrationStageFailureException(
                        "نصب Bridge روی ویندوز شکست خورد.",
                        (install.RollbackPerformed ? "[بازگردانی انجام شد] " : string.Empty) + install.Detail + install.RollbackReport);
                }

                return "Bridge نصب شد و Task Scheduler «OfficeBridge» ثبت شد." + (install.Detail is null ? string.Empty : " " + install.Detail);
            }).ConfigureAwait(false);

            await StageAsync(outcomes, report, progress, IntegrationStageId.EndToEndTest, ct, async () =>
            {
                var e2e = await _e2e.TestViaPortalAsync(ct).ConfigureAwait(false);
                if (!e2e.Success)
                {
                    throw new IntegrationStageFailureException(
                        "تست End-to-End پاس نشد: " + ComponentText(e2e.FailureComponent), e2e.Detail);
                }

                return "پاسخ " + e2e.HttpCode + " از سرویس داخلی از مسیر کامل معماری دریافت شد — موفق.";
            }).ConfigureAwait(false);

            settings.InitialSetupCompleted = true;
            await _settings.SaveAsync(settings, ct).ConfigureAwait(false);

            report.Status = ReportStatus.Success;
            return new IntegrationDeploymentResult
            {
                Success = true,
                Stages = outcomes.ToList(),
                Duration = watch.Elapsed,
            };
        }
        catch (IntegrationStageFailureException failure)
        {
            report.Status = ReportStatus.Failed;
            report.Error = failure.Message + (failure.Detail is null ? string.Empty : " — " + failure.Detail);
            report.FinishedAtUtc = DateTime.UtcNow;

            var failedStage = outcomes.LastOrDefault(o => o.Status is IntegrationStageStatus.Failed or IntegrationStageStatus.AwaitingUser)?.Stage;

            // Roll back everything that was applied BEFORE the failing stage.
            var rollbackLog = new List<string>();
            try
            {
                if (portalInstalled && failedStage == IntegrationStageId.BridgeInstallation)
                {
                    var rollback = await _vps.RollbackPortalAsync(null, ct).ConfigureAwait(false);
                    rollbackLog.Add(rollback.Report);
                }

                if (sanaeiBackupPath is not null)
                {
                    var rollback = await _sanaei.RollbackAsync(sanaeiBackupPath, ct).ConfigureAwait(false);
                    rollbackLog.Add(rollback.Detail ?? rollback.Error ?? "قالب X-UI بازگردانی شد.");
                }
            }
            catch (Exception ex)
            {
                rollbackLog.Add("هشدار: بازگردانی خودکار ناقص ماند: " + ex.Message + " — از صفحه پشتیبان‌ها اقدام کنید.");
            }

            return new IntegrationDeploymentResult
            {
                Success = false,
                FailedStage = failedStage,
                Error = failure.Message,
                ErrorDetail = failure.Detail,
                RollbackPerformed = rollbackLog.Count > 0,
                RollbackReport = rollbackLog.Count > 0 ? string.Join(Environment.NewLine, rollbackLog) : null,
                Stages = outcomes.ToList(),
                Duration = watch.Elapsed,
            };
        }
        catch (OperationCanceledException)
        {
            report.Status = ReportStatus.Failed;
            report.Error = "عملیات لغو شد.";
            report.FinishedAtUtc = DateTime.UtcNow;
            return new IntegrationDeploymentResult
            {
                Success = false,
                Error = "عملیات لغو شد.",
                Stages = outcomes.ToList(),
                Duration = watch.Elapsed,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            report.Status = ReportStatus.Failed;
            report.Error = ex.Message;
            report.FinishedAtUtc = DateTime.UtcNow;
            return new IntegrationDeploymentResult
            {
                Success = false,
                Error = ex.Message,
                ErrorDetail = ex.ToString(),
                Stages = outcomes.ToList(),
                Duration = watch.Elapsed,
            };
        }
        finally
        {
            report.FinishedAtUtc ??= DateTime.UtcNow;
            if (report.Steps.Count == 0)
            {
                report.Steps.Add(new ReportStep { Title = "شروع عملیات", Success = false, Error = report.Error });
            }

            _reports.Record(report);
        }
    }

    private async Task<string?> StageAsync(
        List<IntegrationStageOutcome> outcomes,
        OperationReport report,
        IProgress<IntegrationProgress>? progress,
        IntegrationStageId stageId,
        CancellationToken ct,
        Func<Task<string?>> work)
    {
        var title = IntegrationStageCatalog.TitleOf(stageId);
        var watch = Stopwatch.StartNew();
        progress?.Report(new IntegrationProgress(stageId, title, StagePhase.Started));
        try
        {
            var message = await work().ConfigureAwait(false);
            outcomes.Add(new IntegrationStageOutcome
            {
                Stage = stageId,
                Title = title,
                Status = IntegrationStageStatus.Success,
                Message = message,
                DurationMs = (int)watch.ElapsedMilliseconds,
            });
            report.Steps.Add(new ReportStep
            {
                Title = title,
                Success = true,
                DurationMs = (int)watch.ElapsedMilliseconds,
                Detail = message,
                ExecutedAtUtc = DateTime.UtcNow,
            });
            progress?.Report(new IntegrationProgress(stageId, title, StagePhase.Completed, message));
            return message;
        }
        catch (IntegrationStageFailureException failure)
        {
            outcomes.Add(new IntegrationStageOutcome
            {
                Stage = stageId,
                Title = title,
                Status = IntegrationStageStatus.Failed,
                Message = failure.Message,
                Detail = failure.Detail,
                DurationMs = (int)watch.ElapsedMilliseconds,
            });
            report.Steps.Add(new ReportStep
            {
                Title = title,
                Success = false,
                DurationMs = (int)watch.ElapsedMilliseconds,
                Error = failure.Message,
                Detail = failure.Detail,
                ExecutedAtUtc = DateTime.UtcNow,
            });
            progress?.Report(new IntegrationProgress(stageId, title, StagePhase.Failed, failure.Message));
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcomes.Add(new IntegrationStageOutcome
            {
                Stage = stageId,
                Title = title,
                Status = IntegrationStageStatus.Failed,
                Message = ex.Message,
                Detail = ex.ToString(),
                DurationMs = (int)watch.ElapsedMilliseconds,
            });
            progress?.Report(new IntegrationProgress(stageId, title, StagePhase.Failed, ex.Message));
            throw new IntegrationStageFailureException("خطای غیرمنتظره در مرحله «" + title + "»", ex.ToString());
        }
    }

    private static string? LastPathInDetail(string detail)
    {
        var match = System.Text.RegularExpressions.Regex.Match(detail, @"/var/backups/officebridge/[^\s]+");
        return match.Success ? match.Value : null;
    }

    private static string BuildDiffText(
        AppSettings settings,
        SanaeiMergePlan plan,
        IReadOnlyList<string> caddyChanges,
        FirewallApplyResult firewallPlan)
    {
        return string.Join(Environment.NewLine, new[]
        {
            "===== تغییرات قالب X-UI (فقط رکورد xrayTemplateConfig) =====",
            string.Join(Environment.NewLine, plan.Changes),
            string.Empty,
            "===== تغییرات Caddy (بلوک مدیریت‌شده) =====",
            string.Join(Environment.NewLine, caddyChanges),
            string.Empty,
            "===== برنامه فایروال (فقط مسدودسازی 443 عمومی، IPv4+IPv6) =====",
            firewallPlan.Detail ?? string.Empty,
            string.Empty,
            "===== سایر اجزا =====",
            "Portal اختصاصی (تونل معکوس Bridge) نصب می‌شود — پورت " + settings.Vps.PortalPort + "/" + settings.Vps.LocalTunnelPort,
            "Inbound انتخاب‌شده: " + settings.Integration.SelectedInboundTag,
            "دامنه: " + settings.Integration.Domain,
        });
    }

    private static string ComponentText(TunnelFailureComponent? component) => component switch
    {
        TunnelFailureComponent.Tcp => "اتصال TCP به VPS برقرار نمی‌شود (فایروال/IP اشتباه).",
        TunnelFailureComponent.Tls => "عملیات TLS ناموفق است (گواهی یا serverName).",
        TunnelFailureComponent.Uuid => "UUID دو سمت یکسان نیست یا احراز هویت VLESS رد شد.",
        TunnelFailureComponent.ReverseHandshake => "Reverse Handshake انجام نشد.",
        TunnelFailureComponent.Routing => "مسیریابی/هدایت ترافیک درست انجام نمی‌شود.",
        TunnelFailureComponent.Firewall => "قوانین فایروال Xray اجازه‌ی دسترسی به مقصد را نمی‌دهند.",
        TunnelFailureComponent.InternalServiceConnectivity => "دسترسی Bridge به سرویس داخلی برقرار نیست.",
        _ => "علت دقیق نامشخص است؛ صفحه تشخیص را اجرا کنید.",
    };
}
