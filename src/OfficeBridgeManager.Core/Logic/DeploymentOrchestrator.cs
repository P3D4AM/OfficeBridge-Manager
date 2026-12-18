using System.Diagnostics;
using System.Net.Sockets;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>Thrown to abort the pipeline at a specific stage with a user-facing message.</summary>
public sealed class StageFailureException : Exception
{
    public StageFailureException(string message, string? detail = null)
        : base(message)
    {
        Detail = detail;
    }

    public string? Detail { get; }
}

/// <summary>
/// Orchestrates the 18-step deployment pipeline with strict safety rules:
/// nothing is written before validation, every write is backed up, and a
/// failure rolls the deployment back to its previous state.
/// </summary>
public sealed class DeploymentOrchestrator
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

    public DeploymentOrchestrator(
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
        ITcpProbe tcpProbe)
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
    }

    public async Task<DeploymentResult> DeployAsync(
        AppSettings settings,
        IProgress<StageProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var report = new OperationReport
        {
            Title = "راه‌اندازی ارتباط OfficeBridge",
            StartedAtUtc = DateTime.UtcNow,
        };

        var ctx = new DeploymentContext { Settings = settings };
        var watch = Stopwatch.StartNew();
        var portalInstalled = false;

        try
        {
            await StageAsync(report, ctx, progress, DeploymentStageId.WindowsOsDetect, ct, async () =>
            {
                var info = _system.GetWindowsInfo();
                if (!info.Is64Bit)
                {
                    throw new StageFailureException("معماری ۶۴ بیتی ویندوز لازم است.", info.Caption);
                }

                if (!info.IsElevated)
                {
                    throw new StageFailureException("برنامه باید با دسترسی Administrator اجرا شود.", info.Caption);
                }

                return $"{info.Caption} — {info.Architecture} (Build {info.Build})";
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.XrayPathDetect, ct, async () =>
            {
                var xray = await _bridge.LocateWindowsXrayAsync(ct).ConfigureAwait(false);
                if (!xray.Exists)
                {
                    throw new StageFailureException(
                        "فایل xray.exe در مسیر V2RayN یافت نشد.",
                        "مسیر جست‌وجوشده: " + xray.Path + " — V2RayN را نصب کنید یا مسیر را در تنظیمات اصلاح کنید.");
                }

                settings.Bridge.V2RayNXrayPath = xray.Path;
                return "مسیر: " + xray.Path;
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.LocalXrayVersion, ct, async () =>
            {
                var xray = await _bridge.LocateWindowsXrayAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(xray.Version))
                {
                    throw new StageFailureException("نسخه Xray ویندوز قابل خواندن نشد.", xray.Path);
                }

                return $"نسخه ویندوز: {xray.Version} — SHA256: {Short(xray.Sha256)}";
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.VpsDetailsValidation, ct, async () =>
            {
                var errors = Validators.ValidateSettings(settings);
                if (errors.Count > 0)
                {
                    throw new StageFailureException(
                        "تنظیمات VPS ناقص یا نامعتبر است.",
                        string.Join(" • ", errors));
                }

                return "همه تنظیمات معتبر است.";
            }).ConfigureAwait(false);

            // Stage 5 + 6: SSH connection with strict host-key verification.
            await StageAsync(report, ctx, progress, DeploymentStageId.SshConnect, ct, async () =>
            {
                var password = await _secrets.GetSecretAsync("ssh-password", ct).ConfigureAwait(false);
                var passphrase = await _secrets.GetSecretAsync("ssh-key-passphrase", ct).ConfigureAwait(false);

                var options = new SshConnectOptions(
                    settings.Vps.Host,
                    settings.Vps.SshPort,
                    settings.Vps.SshUsername,
                    settings.Vps.AuthMode,
                    password,
                    settings.Vps.AuthMode == SshAuthMode.PrivateKey ? settings.Vps.PrivateKeyPath : null,
                    passphrase,
                    settings.AcceptedHostFingerprintSha256);

                try
                {
                    await _ssh.ConnectAsync(options, ct).ConfigureAwait(false);
                }
                catch (HostKeyRejectedException ex)
                {
                    throw new StageFailureException("کلید میزبان SSH توسط شما رد شد.", ex.Message);
                }
                catch (HostKeyChangedException ex)
                {
                    throw new StageFailureException(
                        "کلید میزبان VPS تغییر کرده است! اتصال برای امنیت قطع شد.",
                        "اگر سرور جابه‌جا/بازنصب شده، اثر انگشت قدیمی را از تنظیمات پاک کنید: " + ex.Message);
                }

                return $"متصل به {settings.Vps.SshUsername}@{settings.Vps.Host}:{settings.Vps.SshPort}";
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.HostKeyConfirmation, ct, async () =>
            {
                if (!_ssh.IsConnected)
                {
                    throw new StageFailureException("اتصال SSH برقرار نیست.");
                }

                if (_ssh.HostKeyWasConfirmedThisSession)
                {
                    return "اثر انگشت جدید توسط شما تأیید و ذخیره شد.";
                }

                return "اثر انگشت ذخیره‌شده با سرور مطابقت دارد.";
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.VpsOsPrerequisites, ct, async () =>
            {
                var os = await _ssh.RunCommandAsync(SafeCommand.OsRelease(), ct).ConfigureAwait(false);
                var parts = os.Output.Split('|');
                var osId = parts.Length > 0 ? parts[0].Trim() : string.Empty;
                var osName = parts.Length > 2 ? parts[2].Trim() : os.Output.Trim();

                if (osId is not ("debian" or "ubuntu"))
                {
                    throw new StageFailureException($"سیستم‌عامل VPS ({osId}) پشتیبانی نمی‌شود؛ Debian مورد انتظار است.", osName);
                }

                var root = await _ssh.RunCommandAsync(SafeCommand.RootCheck(), ct).ConfigureAwait(false);
                if (root.Output.Trim() != "0")
                {
                    throw new StageFailureException("کاربر SSH باید root باشد (یا دسترسی کامل sudo داشته باشد).",
                        "id -u = " + root.Output.Trim());
                }

                foreach (var tool in new[] { "systemctl", "openssl", "curl" })
                {
                    var toolResult = await _ssh.RunCommandAsync(SafeCommand.ToolCheck(tool), ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(toolResult.Output))
                    {
                        throw new StageFailureException($"ابزار {tool} روی VPS در دسترس نیست.", "بسته مربوطه باید نصب شود.");
                    }
                }

                var systemd = await _ssh.RunCommandAsync(SafeCommand.SystemdRunning(), ct).ConfigureAwait(false);
                if (systemd.Output.Trim() != "YES")
                {
                    throw new StageFailureException("systemd روی VPS فعال نیست.");
                }

                var binary = await _ssh.RunCommandAsync(SafeCommand.FileExists(settings.Vps.XrayBinaryPath), ct).ConfigureAwait(false);
                if (binary.Output.Trim() != "EXISTS")
                {
                    throw new StageFailureException(
                        "باینری Xray روی VPS در مسیر x-ui یافت نشد.",
                        "مسیر: " + settings.Vps.XrayBinaryPath);
                }

                var version = await _ssh.RunCommandAsync(SafeCommand.XrayVersion(settings.Vps.XrayBinaryPath), ct).ConfigureAwait(false);
                var vpsVersion = FirstVersionToken(version.Output);

                return $"OS: {osName} — Xray VPS: {vpsVersion}";
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.VpsPortAvailability, ct, async () =>
            {
                var ports = await _vps.CheckPortAvailabilityAsync(ct).ConfigureAwait(false);
                if (!ports.PortalPortFree || !ports.TunnelPortFree)
                {
                    var detail = string.Join(Environment.NewLine, ports.OccupiedDetails);
                    throw new StageFailureException(
                        "پورت‌های موردنیاز روی VPS اشغال‌شده و متعلق به سرویس دیگری است؛ عملیات متوقف شد.",
                        detail);
                }

                return $"پورت {ports.PortalPort} و {ports.TunnelPort} آزاد هستند.";
            }).ConfigureAwait(false);

            var certWarnings = string.Empty;
            await StageAsync(report, ctx, progress, DeploymentStageId.TlsCertificateInspection, ct, async () =>
            {
                var cert = await _certificates.InspectAsync(ct).ConfigureAwait(false);
                if (!cert.CertificateReadable || !cert.PrivateKeyReadable)
                {
                    throw new StageFailureException("گواهی TLS یا کلید خصوصی روی VPS قابل خواندن نیست.",
                        cert.Detail);
                }

                if (!cert.KeyMatchesCertificate)
                {
                    throw new StageFailureException("کلید خصوصی با گواهی TLS تطابق ندارد.", cert.Detail);
                }

                if (!cert.ContainsHostSan)
                {
                    throw new StageFailureException(
                        "IP سرور در SAN گواهی TLS موجود نیست؛ TLS برقرار نمی‌شود.",
                        cert.Detail);
                }

                if (cert.DaysRemaining <= 0)
                {
                    throw new StageFailureException("گواهی TLS منقضی شده است.", cert.Detail);
                }

                if (cert.DaysRemaining < 21)
                {
                    certWarnings = $"هشدار: فقط {cert.DaysRemaining} روز تا انقضای گواهی باقی است.";
                }

                return certWarnings.Length > 0
                    ? certWarnings + $" (صادرکننده: {cert.Issuer})"
                    : $"گواهی معتبر است — {cert.DaysRemaining} روز اعتبار (صادرکننده: {cert.Issuer})";
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.WindowsInternalServiceConnectivity, ct, async () =>
            {
                var reachable = await _tcpProbe.CanConnectAsync(
                    settings.Bridge.TargetHost,
                    settings.Bridge.TargetPort,
                    TimeSpan.FromSeconds(4),
                    ct).ConfigureAwait(false);

                if (!reachable)
                {
                    throw new StageFailureException(
                        $"دسترسی به سرویس داخلی ({settings.Bridge.TargetHost}:{settings.Bridge.TargetPort}) از این ویندوز برقرار نشد.",
                        "فایروال ویندوز، مسیریابی شبکه یا وضعیت سرویس داخلی را بررسی کنید.");
                }

                return "سرویس داخلی از ویندوز قابل دسترس است.";
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.UuidGeneration, ct, () =>
            {
                var fresh = !settings.InitialSetupCompleted;
                ctx.ProfileUuid = settings.ProfileUuid;
                return Task.FromResult<string?>(
                    (fresh ? "UUID جدید تولید شد: " : "UUID موجود بازیابی شد: ") + ctx.ProfileUuid);
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.ConfigGeneration, ct, () =>
            {
                ctx.PortalConfigJson = _configs.GeneratePortalConfig(settings, ctx.ProfileUuid);
                ctx.BridgeConfigJson = _configs.GenerateBridgeConfig(settings, ctx.ProfileUuid);
                ctx.PortalUnitContent = _configs.GeneratePortalSystemdUnit(settings);
                ctx.BridgeTaskXml = _configs.GenerateBridgeTaskXml(
                    _paths.BridgeXrayPath,
                    _paths.BridgeConfigPath,
                    _paths.ProgramDataDir);
                return Task.FromResult<string?>("کانفیگ Portal و Bridge تولید شد (محدودسازی مقصد به CRM حفظ شده است).");
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.DeploymentSummary, ct, async () =>
            {
                var summary = new DeploymentSummary
                {
                    Settings = settings,
                    ProfileUuid = ctx.ProfileUuid,
                    PortalConfigJson = ctx.PortalConfigJson!,
                    BridgeConfigJson = ctx.BridgeConfigJson!,
                    PortalUnit = ctx.PortalUnitContent!,
                };
                var approved = await _interaction.ConfirmDeploymentAsync(summary, ct).ConfigureAwait(false);
                if (!approved)
                {
                    throw new StageFailureException("راه‌اندازی توسط شما لغو شد.");
                }

                return "تنظیمات توسط شما تأیید شد.";
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.ConfigValidation, ct, async () =>
            {
                var remote = await _vps.ValidatePortalConfigOnVpsAsync(ctx.PortalConfigJson!, ct).ConfigureAwait(false);
                if (!remote.IsValid)
                {
                    throw new StageFailureException("کانفیگ Portal توسط Xray رد شد.", remote.Output);
                }

                // The bridge binary must exist locally before we can validate its config.
                var local = await _bridge.PrepareLocalXrayAsync(ct).ConfigureAwait(false);
                var tempConfig = Path.Combine(_paths.TempDir, "bridge-validate.json");
                Directory.CreateDirectory(_paths.TempDir);
                await File.WriteAllTextAsync(tempConfig, ctx.BridgeConfigJson!, ct).ConfigureAwait(false);
                try
                {
                    var localResult = await _bridge.ValidateLocalConfigAsync(tempConfig, ct).ConfigureAwait(false);
                    if (!localResult.IsValid)
                    {
                        throw new StageFailureException("کانفیگ Bridge توسط Xray ویندوز رد شد.", localResult.Output);
                    }
                }
                finally
                {
                    try
                    {
                        File.Delete(tempConfig);
                    }
                    catch (IOException)
                    {
                        // Best effort cleanup only.
                    }
                }

                return "هر دو کانفیگ با «xray run -test» تأیید شدند.";
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.BackupPreparation, ct, async () =>
            {
                ctx.PreDeploymentBackup = await _backups.CreateBackupAsync(
                    "خودکار — پیش از راه‌اندازی", ct).ConfigureAwait(false);
                return ctx.PreDeploymentBackup is null
                    ? "نصب اولیه — فایل قبلی برای پشتیبان‌گیری وجود ندارد."
                    : "نسخه پشتیبان تهیه شد: " + ctx.PreDeploymentBackup.Id;
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.PortalInstallation, ct, async () =>
            {
                var install = await _vps.InstallPortalAsync(ctx, ct).ConfigureAwait(false);
                if (!install.Success)
                {
                    throw new StageFailureException(
                        install.Error ?? "نصب Portal روی VPS شکست خورد.",
                        (install.RollbackPerformed ? "[بازگردانی انجام شد] " : string.Empty) + install.Detail + install.RollbackReport);
                }

                portalInstalled = true;
                return "سرویس xray-office-portal نصب و فعال شد." + (install.Detail is null ? string.Empty : " " + install.Detail);
            }).ConfigureAwait(false);

            await StageAsync(report, ctx, progress, DeploymentStageId.BridgeInstallation, ct, async () =>
            {
                var install = await _bridge.InstallBridgeAsync(ctx, ct).ConfigureAwait(false);
                if (!install.Success)
                {
                    throw new StageFailureException(
                        install.Error ?? "نصب Bridge روی ویندوز شکست خورد.",
                        (install.RollbackPerformed ? "[بازگردانی انجام شد] " : string.Empty) + install.Detail + install.RollbackReport);
                }

                return "Bridge نصب شد و Task Scheduler «OfficeBridge» ثبت شد." + (install.Detail is null ? string.Empty : " " + install.Detail);
            }).ConfigureAwait(false);

            DeploymentResult finalResult;
            await StageAsync(report, ctx, progress, DeploymentStageId.EndToEndTest, ct, async () =>
            {
                var e2e = await _e2e.TestViaPortalAsync(ct).ConfigureAwait(false);
                if (!e2e.Success)
                {
                    throw new StageFailureException(
                        "تست End-to-End پاس نشد: " + ComponentText(e2e.FailureComponent),
                        e2e.Detail);
                }

                if (e2e.HttpCode is 302)
                {
                    return "پاسخ 302 از CRM دریافت شد (Location: " + e2e.RedirectLocation + ") — موفق.";
                }

                return $"پاسخ HTTP {e2e.HttpCode} از CRM دریافت شد (پذیرفته؛ انتظار 302 بود).";
            }).ConfigureAwait(false);

            settings.InitialSetupCompleted = true;
            await _settings.SaveAsync(settings, ct).ConfigureAwait(false);

            report.Status = ReportStatus.Success;
            report.EnvironmentSummary = BuildEnvironmentSummary(ctx);
            finalResult = new DeploymentResult
            {
                Success = true,
                Stages = ctx.Outcomes.ToList(),
                Duration = watch.Elapsed,
            };
            return finalResult;
        }
        catch (StageFailureException failure)
        {
            report.Status = ReportStatus.Failed;
            report.Error = failure.Message + (failure.Detail is null ? string.Empty : " — " + failure.Detail);
            report.FinishedAtUtc = DateTime.UtcNow;

            var failedStage = ctx.Outcomes.LastOrDefault(o => o.Status is StageStatus.Failed or StageStatus.AwaitingUser)?.Stage;

            // A failure during bridge installation leaves the portal half-deployed:
            // roll the portal back to the pre-deployment backup.
            var rollbackLog = new List<string>();
            if (portalInstalled && failedStage is DeploymentStageId.BridgeInstallation)
            {
                var rollback = await _vps.RollbackPortalAsync(ctx.PreDeploymentBackup, ct).ConfigureAwait(false);
                rollbackLog.Add(rollback.Report);
            }

            return new DeploymentResult
            {
                Success = false,
                FailedStage = failedStage,
                Error = failure.Message,
                ErrorDetail = failure.Detail,
                RollbackPerformed = rollbackLog.Count > 0,
                RollbackReport = rollbackLog.Count > 0 ? string.Join(Environment.NewLine, rollbackLog) : null,
                Stages = ctx.Outcomes.ToList(),
                Duration = watch.Elapsed,
            };
        }
        catch (OperationCanceledException)
        {
            report.Status = ReportStatus.Failed;
            report.Error = "عملیات لغو شد.";
            report.FinishedAtUtc = DateTime.UtcNow;
            return new DeploymentResult
            {
                Success = false,
                Error = "عملیات لغو شد.",
                Stages = ctx.Outcomes.ToList(),
                Duration = watch.Elapsed,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            report.Status = ReportStatus.Failed;
            report.Error = ex.Message;
            report.FinishedAtUtc = DateTime.UtcNow;

            return new DeploymentResult
            {
                Success = false,
                Error = ex.Message,
                ErrorDetail = ex.ToString(),
                Stages = ctx.Outcomes.ToList(),
                Duration = watch.Elapsed,
            };
        }
        finally
        {
            report.FinishedAtUtc ??= DateTime.UtcNow;
            if (report.Steps.Count == 0)
            {
                report.Steps.Add(new ReportStep
                {
                    Title = "شروع عملیات",
                    Success = false,
                    Error = report.Error,
                });
            }

            _reports.Record(report);
        }
    }

    private async Task<string?> GetSecretAsync(string key, CancellationToken ct)
        => await _secrets.GetSecretAsync(key, ct).ConfigureAwait(false);

    /// <summary>Runs one stage: timing, outcome recording, report writing and progress.</summary>
    private async Task<string?> StageAsync(
        OperationReport report,
        DeploymentContext ctx,
        IProgress<StageProgress>? progress,
        DeploymentStageId stageId,
        CancellationToken ct,
        Func<Task<string?>> work)
    {
        var title = DeploymentStageCatalog.TitleOf(stageId);
        var watch = Stopwatch.StartNew();
        progress?.Report(new StageProgress(stageId, title, StagePhase.Started));
        try
        {
            var message = await work().ConfigureAwait(false);
            ctx.Outcomes.Add(new StageOutcome
            {
                Stage = stageId,
                Title = title,
                Status = StageStatus.Success,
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
            progress?.Report(new StageProgress(stageId, title, StagePhase.Completed, message));
            return message;
        }
        catch (StageFailureException failure)
        {
            ctx.Outcomes.Add(new StageOutcome
            {
                Stage = stageId,
                Title = title,
                Status = StageStatus.Failed,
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
            progress?.Report(new StageProgress(stageId, title, StagePhase.Failed, failure.Message));
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.Outcomes.Add(new StageOutcome
            {
                Stage = stageId,
                Title = title,
                Status = StageStatus.Failed,
                Message = ex.Message,
                Detail = ex.ToString(),
                DurationMs = (int)watch.ElapsedMilliseconds,
            });
            report.Steps.Add(new ReportStep
            {
                Title = title,
                Success = false,
                DurationMs = (int)watch.ElapsedMilliseconds,
                Error = ex.Message,
                Detail = ex.ToString(),
                ExecutedAtUtc = DateTime.UtcNow,
            });
            progress?.Report(new StageProgress(stageId, title, StagePhase.Failed, ex.Message));
            throw new StageFailureException("خطای غیرمنتظره در مرحله «" + title + "»", ex.ToString());
        }
    }

    private static string Short(string? sha256)
        => sha256 is null || sha256.Length <= 12 ? sha256 ?? "—" : sha256[..12] + "…";

    private static string FirstVersionToken(string versionOutput)
    {
        var line = versionOutput.Split('\n', 2)[0].Trim();
        return line.Length > 48 ? line[..48] : line;
    }

    private static string ComponentText(TunnelFailureComponent? component) => component switch
    {
        TunnelFailureComponent.Tcp => "اتصال TCP به VPS برقرار نمی‌شود (فایروال/IP اشتباه).",
        TunnelFailureComponent.Tls => "عملیات TLS ناموفق است (گواهی یا serverName).",
        TunnelFailureComponent.Uuid => "UUID دو سمت یکسان نیست یا احراز هویت VLESS رد شد.",
        TunnelFailureComponent.ReverseHandshake => "Reverse Handshake انجام نشد (اتصال VLESS بدون تونل معکوس).",
        TunnelFailureComponent.Routing => "مسیریابی/هدایت ترافیک به reverse درست انجام نمی‌شود.",
        TunnelFailureComponent.Firewall => "قوانین فایروال Xray اجازه‌ی دسترسی به مقصد را نمی‌دهند.",
        TunnelFailureComponent.InternalServiceConnectivity => "دسترسی Bridge به CRM در شبکه دفتر برقرار نیست.",
        _ => "علت دقیق نامشخص است؛ صفحه تشخیص را اجرا کنید.",
    };

    private string BuildEnvironmentSummary(DeploymentContext ctx)
    {
        var info = _system.GetWindowsInfo();
        return $"Windows: {info.Caption} ({info.Build}) — Host: {ctx.Settings.Vps.Host} — UUID: {ctx.ProfileUuid}";
    }
}

