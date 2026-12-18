using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Infrastructure.Diagnostics;

/// <summary>
/// Implements the full troubleshooting suite. Every failure carries a cause
/// and a concrete fix; reverse-tunnel failures are localized to the failing
/// chain component (TCP / TLS / UUID / handshake / routing / firewall / internal service).
/// </summary>
public sealed partial class DiagnosticsService : IDiagnosticsService
{
    private static readonly DiagnosticId[] Order =
    {
        DiagnosticId.SshConnection,
        DiagnosticId.HostKeyValidation,
        DiagnosticId.VpsOperatingSystem,
        DiagnosticId.VpsXrayVersion,
        DiagnosticId.WindowsXrayVersion,
        DiagnosticId.CertificateReadability,
        DiagnosticId.CertificateExpiration,
        DiagnosticId.CertificateSanIpValidation,
        DiagnosticId.CertificateKeyMatching,
        DiagnosticId.TcpPortAvailability,
        DiagnosticId.WindowsToInternalServiceConnection,
        DiagnosticId.WindowsToPortalConnection,
        DiagnosticId.PortalServiceStatus,
        DiagnosticId.BridgeTaskStatus,
        DiagnosticId.XrayConfigurationValidation,
        DiagnosticId.ReverseTunnelConnectivity,
        DiagnosticId.EndToEndHttpTest,
    };

    private readonly ISshService _ssh;
    private readonly IVpsDeploymentService _vps;
    private readonly IBridgeDeploymentService _bridge;
    private readonly ICertificateInspector _certificates;
    private readonly IEndToEndTester _e2e;
    private readonly ISettingsService _settings;
    private readonly IPathProvider _paths;
    private readonly ISecretStore _secrets;

    public DiagnosticsService(
        ISshService ssh,
        IVpsDeploymentService vps,
        IBridgeDeploymentService bridge,
        ICertificateInspector certificates,
        IEndToEndTester e2e,
        ISettingsService settings,
        IPathProvider paths,
        ISecretStore secrets)
    {
        _ssh = ssh;
        _vps = vps;
        _bridge = bridge;
        _certificates = certificates;
        _e2e = e2e;
        _settings = settings;
        _paths = paths;
        _secrets = secrets;
    }

    public async Task<IReadOnlyList<DiagnosticResult>> RunAllAsync(IProgress<StageProgress>? progress, CancellationToken ct)
    {
        var results = new List<DiagnosticResult>();
        foreach (var id in Order)
        {
            progress?.Report(new StageProgress(
                (DeploymentStageId)(-1), TitleOf(id), StagePhase.Started));
            var result = await RunAsync(id, ct).ConfigureAwait(false);
            results.Add(result);
            progress?.Report(new StageProgress(
                (DeploymentStageId)(-1), TitleOf(id), result.Status == CheckStatus.Failed ? StagePhase.Failed : StagePhase.Completed,
                result.Detail));
        }

        return results;
    }

    public Task<DiagnosticResult> RunAsync(DiagnosticId id, CancellationToken ct) => id switch
    {
        DiagnosticId.SshConnection => CheckSshConnectionAsync(ct),
        DiagnosticId.HostKeyValidation => CheckHostKeyAsync(ct),
        DiagnosticId.VpsOperatingSystem => CheckVpsOsAsync(ct),
        DiagnosticId.VpsXrayVersion => CheckVpsXrayVersionAsync(ct),
        DiagnosticId.WindowsXrayVersion => CheckWindowsXrayVersionAsync(ct),
        DiagnosticId.CertificateReadability => CheckCertificateAsync(ct, include: CertAspect.Readability),
        DiagnosticId.CertificateExpiration => CheckCertificateAsync(ct, include: CertAspect.Expiration),
        DiagnosticId.CertificateSanIpValidation => CheckCertificateAsync(ct, include: CertAspect.San),
        DiagnosticId.CertificateKeyMatching => CheckCertificateAsync(ct, include: CertAspect.Matching),
        DiagnosticId.TcpPortAvailability => CheckPortAvailabilityAsync(ct),
        DiagnosticId.WindowsToInternalServiceConnection => CheckTcpAsync(_settings.Current.Bridge.TargetHost, _settings.Current.Bridge.TargetPort, "سرویس داخلی", ct),
        DiagnosticId.WindowsToPortalConnection => CheckTcpAsync(_settings.Current.Vps.Host, _settings.Current.Vps.PortalPort, "Portal", ct),
        DiagnosticId.PortalServiceStatus => CheckPortalServiceAsync(ct),
        DiagnosticId.BridgeTaskStatus => CheckBridgeAsync(ct),
        DiagnosticId.XrayConfigurationValidation => CheckConfigValidationAsync(ct),
        DiagnosticId.ReverseTunnelConnectivity => CheckReverseTunnelAsync(ct),
        DiagnosticId.EndToEndHttpTest => CheckEndToEndAsync(ct),
        _ => throw new ArgumentOutOfRangeException(nameof(id)),
    };

    // ------------------------------------------------------------ individual checks

    private async Task<DiagnosticResult> CheckSshConnectionAsync(CancellationToken ct)
    {
        if (_ssh.IsConnected)
        {
            return Pass(DiagnosticId.SshConnection, "اتصال SSH فعال است (" + _ssh.ConnectedHost + ").");
        }

        try
        {
            var options = await BuildConnectOptionsAsync(ct).ConfigureAwait(false);
            await _ssh.ConnectAsync(options, ct).ConfigureAwait(false);
            return Pass(DiagnosticId.SshConnection, "اتصال SSH برقرار شد.");
        }
        catch (Exception ex)
        {
            return Fail(DiagnosticId.SshConnection, ex.Message,
                "IP/پورت SSH، فایروال VPS و اعتبارنامه (رمز یا کلید) را بررسی کنید.");
        }
    }

    private Task<DiagnosticResult> CheckHostKeyAsync(CancellationToken ct)
    {
        var stored = _settings.Current.AcceptedHostFingerprintSha256;
        if (string.IsNullOrWhiteSpace(stored))
        {
            return Task.FromResult(Warn(DiagnosticId.HostKeyValidation,
                "هنوز اثر انگشتی تأیید و ذخیره نشده است؛ در اولین اتصال از شما پرسیده می‌شود.",
                "در اولین اتصال SSH، اثر انگشت را با دقت مقایسه و در صورت صحت تأیید کنید."));
        }

        return Task.FromResult(Pass(DiagnosticId.HostKeyValidation,
            "اثر انگشت ذخیره‌شده: SHA256 " + stored + " — هر تغییر کلید به‌صورت خودکار رد می‌شود."));
    }

    private async Task<DiagnosticResult> CheckVpsOsAsync(CancellationToken ct)
    {
        var connected = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        if (!connected)
        {
            return SkipNeedsSsh(DiagnosticId.VpsOperatingSystem);
        }

        var os = await _ssh.RunCommandAsync(SafeCommand.OsRelease(), ct).ConfigureAwait(false);
        var parts = os.Output.Split('|');
        var id = parts.Length > 0 ? parts[0].Trim() : "?";
        var name = parts.Length > 2 ? parts[2].Trim() : os.Output.Trim();

        return id is "debian" or "ubuntu"
            ? Pass(DiagnosticId.VpsOperatingSystem, name)
            : Fail(DiagnosticId.VpsOperatingSystem, "سیستم‌عامل پشتیبانی‌نشده: " + name, "Debian/Ubuntu مورد انتظار است.");
    }

    private async Task<DiagnosticResult> CheckVpsXrayVersionAsync(CancellationToken ct)
    {
        var connected = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        if (!connected)
        {
            return SkipNeedsSsh(DiagnosticId.VpsXrayVersion);
        }

        var version = await _ssh.RunCommandAsync(
            SafeCommand.XrayVersion(_settings.Current.Vps.XrayBinaryPath), ct).ConfigureAwait(false);
        if (!version.IsSuccess)
        {
            return Fail(DiagnosticId.VpsXrayVersion, "اجرای باینری Xray ناموفق بود: " + version.Output.Trim(),
                "مسیر باینری Xray در تنظیمات را بررسی کنید.");
        }

        return Pass(DiagnosticId.VpsXrayVersion, FirstLine(version.Output));
    }

    private async Task<DiagnosticResult> CheckWindowsXrayVersionAsync(CancellationToken ct)
    {
        var xray = await _bridge.LocateWindowsXrayAsync(ct).ConfigureAwait(false);
        if (!xray.Exists)
        {
            return Fail(DiagnosticId.WindowsXrayVersion, "xray.exe یافت نشد: " + xray.Path,
                "V2RayN را نصب کنید یا مسیر آن را در تنظیمات اصلاح کنید.");
        }

        return Pass(DiagnosticId.WindowsXrayVersion,
            $"نسخه: {xray.Version} — SHA256: {(xray.Sha256 ?? "—")[..Math.Min(16, xray.Sha256?.Length ?? 1)]}…");
    }

    private async Task<DiagnosticResult> CheckCertificateAsync(CancellationToken ct, CertAspect include)
    {
        var connected = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        if (!connected)
        {
            return SkipNeedsSsh(ForAspect(include));
        }

        var cert = await _certificates.InspectAsync(ct).ConfigureAwait(false);
        return include switch
        {
            CertAspect.Readability => (cert.CertificateReadable && cert.PrivateKeyReadable
                ? Pass(ForAspect(include), "گواهی و کلید خصوصی از مسیرهای Symlink قابل خواندن هستند.")
                : Fail(ForAspect(include), cert.Detail ?? string.Empty,
                    "مسیر گواهی/کلید در تنظیمات و دسترسی کاربر سرویس را بررسی کنید.")),
            CertAspect.Expiration => (cert.DaysRemaining > 21
                ? Pass(ForAspect(include), $"{cert.DaysRemaining} روز اعتبار باقی است (تا {cert.NotAfter:u}).")
                : cert.DaysRemaining > 0
                    ? Warn(ForAspect(include), $"فقط {cert.DaysRemaining} روز تا انقضا باقی است.", "گواهی را تمدید کنید.")
                    : Fail(ForAspect(include), "گواهی منقضی شده است.", "گواهی را تمدید و Symlinkها را بررسی کنید.")),
            CertAspect.San => (cert.ContainsHostSan
                ? Pass(ForAspect(include), "IP سرور در SAN گواهی موجود است.")
                : Fail(ForAspect(include), "IP سرور در SAN گواهی نیست؛ اتصال TLS ویندوز (serverName) رد می‌شود.",
                    "گواهی باید برای همین IP صادر شده باشد.")),
            CertAspect.Matching => (cert.KeyMatchesCertificate
                ? Pass(ForAspect(include), "کلید خصوصی با گواهی تطابق دارد.")
                : Fail(ForAspect(include), "کلید خصوصی با گواهی تطابق ندارد.",
                    "مسیرهای Symlink گواهی و کلید را بررسی کنید (احتمال جابه‌جایی پس از تمدید).")),
            _ => throw new ArgumentOutOfRangeException(nameof(include)),
        };
    }

    private async Task<DiagnosticResult> CheckPortAvailabilityAsync(CancellationToken ct)
    {
        var connected = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        if (!connected)
        {
            return SkipNeedsSsh(DiagnosticId.TcpPortAvailability);
        }

        var report = await _vps.CheckPortAvailabilityAsync(ct).ConfigureAwait(false);
        if (!report.PortalPortFree || !report.TunnelPortFree)
        {
            return Fail(DiagnosticId.TcpPortAvailability,
                "پورت‌های اشغال‌شده:" + Environment.NewLine + string.Join(Environment.NewLine, report.OccupiedDetails),
                "سرویس اشغال‌کننده را شناسایی و پورت را آزاد کنید؛ برنامه به منابع دیگر دست نمی‌زند.");
        }

        return Pass(DiagnosticId.TcpPortAvailability,
            $"پورت {report.PortalPort} (عمومی) و {report.TunnelPort} (لوکال) آزاد/در اختیار سرویس خود ما هستند.");
    }

    private async Task<DiagnosticResult> CheckTcpAsync(string host, int port, string target, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            return Pass(ForTarget(target), $"{target} روی {host}:{port} پاسخ TCP داد.");
        }
        catch (Exception)
        {
            return Fail(ForTarget(target), $"اتصال TCP به {target} ({host}:{port}) ناموفق بود.",
                target == "CRM"
                    ? "فایروال ویندوز/شبکه و روشن بودن سرور CRM را بررسی کنید."
                    : "IP و پورت Portal، فایروال VPS و مسیریابی اینترنت را بررسی کنید.");
        }
    }

    private async Task<DiagnosticResult> CheckPortalServiceAsync(CancellationToken ct)
    {
        var connected = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        if (!connected)
        {
            return SkipNeedsSsh(DiagnosticId.PortalServiceStatus);
        }

        var snapshot = await _vps.GetPortalStatusAsync(ct).ConfigureAwait(false);
        return snapshot.State switch
        {
            ServiceState.Running => Pass(DiagnosticId.PortalServiceStatus,
                $"سرویس فعال است (PID {snapshot.Pid})."),
            ServiceState.Stopped => Fail(DiagnosticId.PortalServiceStatus, "سرویس Portal متوقف است.",
                "از صفحه سرویس‌ها Start را بزنید یا با SSH بررسی کنید: systemctl status xray-office-portal"),
            ServiceState.Failed => Fail(DiagnosticId.PortalServiceStatus, "سرویس Portal در حالت failed است." + Environment.NewLine + snapshot.RecentLog,
                "لاگ بالا را بخوانید؛ معمولاً علت، کانفیگ یا گواهی است."),
            ServiceState.NotInstalled => Fail(DiagnosticId.PortalServiceStatus, "سرویس نصب نشده است.",
                "راه‌اندازی اولیه (ویزارد) را اجرا کنید."),
            _ => Warn(DiagnosticId.PortalServiceStatus, "وضعیت سرویس قابل تشخیص نیست."),
        };
    }

    private async Task<DiagnosticResult> CheckBridgeAsync(CancellationToken ct)
    {
        var snapshot = await _bridge.GetBridgeStatusAsync(ct).ConfigureAwait(false);
        var lines = snapshot.State switch
        {
            ServiceState.Running => "پردازش Bridge در حال اجراست (PID " + snapshot.Pid + ").",
            ServiceState.Stopped => "پردازش Bridge اجرا نمی‌شود (Task ثبت است).",
            ServiceState.NotInstalled => "Bridge نصب نشده است.",
            _ => "وضعیت Bridge نامشخص است.",
        };

        var status = snapshot.State == ServiceState.Running ? CheckStatus.Passed :
            snapshot.State == ServiceState.Stopped ? CheckStatus.Failed :
            snapshot.State == ServiceState.NotInstalled ? CheckStatus.Failed : CheckStatus.Warning;
        var result = new DiagnosticResult
        {
            Id = DiagnosticId.BridgeTaskStatus,
            Title = TitleOf(DiagnosticId.BridgeTaskStatus),
            Status = status,
            Detail = lines + Environment.NewLine + snapshot.StatusText,
            Hint = status == CheckStatus.Passed ? null : "از صفحه سرویس‌ها Bridge را Start کنید؛ در صورت قطع مجدد، لاگ خطا را ببینید.",
        };
        return result;
    }

    private async Task<DiagnosticResult> CheckConfigValidationAsync(CancellationToken ct)
    {
        var details = new List<string>();

        var connected = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        if (connected)
        {
            var portalConfig = await _ssh.ReadTextFileAsync(WellKnown.RemotePortalConfigPath, ct).ConfigureAwait(false);
            if (portalConfig is null)
            {
                details.Add("کانفیگ Portal روی VPS موجود نیست.");
            }
            else
            {
                var outcome = await _vps.ValidatePortalConfigOnVpsAsync(portalConfig, ct).ConfigureAwait(false);
                details.Add("Portal: " + (outcome.IsValid ? "معتبر" : "نامعتبر — " + outcome.Output));
            }
        }
        else
        {
            details.Add("Portal: بررسی نشد (SSH قطع).");
        }

        if (File.Exists(_paths.BridgeConfigPath))
        {
            var localOutcome = await _bridge.ValidateLocalConfigAsync(_paths.BridgeConfigPath, ct).ConfigureAwait(false);
            details.Add("Bridge: " + (localOutcome.IsValid ? "معتبر" : "نامعتبر — " + localOutcome.Output));
        }
        else
        {
            details.Add("Bridge: کانفیگ ویندوز موجود نیست.");
        }

        var failed = details.Any(d => d.Contains("نامعتبر", StringComparison.Ordinal));
        return failed
            ? Fail(DiagnosticId.XrayConfigurationValidation, string.Join(Environment.NewLine, details),
                "کانفیگ معتبر نیست؛ معمولاً پس از تغییر تنظیمات باید دوباره Deploy کنید.")
            : Pass(DiagnosticId.XrayConfigurationValidation, string.Join(Environment.NewLine, details));
    }

    private async Task<DiagnosticResult> CheckReverseTunnelAsync(CancellationToken ct)
    {
        var s = _settings.Current;

        // 1. TCP from Windows to the portal.
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            using var client = new TcpClient();
            await client.ConnectAsync(s.Vps.Host, s.Vps.PortalPort, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return Fail(DiagnosticId.ReverseTunnelConnectivity, "اتصال TCP به VPS برقرار نشد.",
                "فایروال VPS یا مسیریابی اینترنت دفتر را بررسی کنید.",
                TunnelFailureComponent.Tcp);
        }

        // 2. TLS handshake with serverName = server IP.
        try
        {
            using var tlsClient = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            await tlsClient.ConnectAsync(s.Vps.Host, s.Vps.PortalPort, timeoutCts.Token).ConfigureAwait(false);
            using var ssl = new SslStream(tlsClient.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = s.Vps.Host,
            }, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return Fail(DiagnosticId.ReverseTunnelConnectivity, "TLS با سرور برقرار نشد (گواهی/SNI).",
                "گواهی سرور و serverName (باید IP سرور باشد) را بررسی کنید.",
                TunnelFailureComponent.Tls);
        }

        // 3. Both ends running.
        var bridgeSnapshot = await _bridge.GetBridgeStatusAsync(ct).ConfigureAwait(false);
        if (bridgeSnapshot.State != ServiceState.Running)
        {
            return Fail(DiagnosticId.ReverseTunnelConnectivity, "پردازش Bridge در ویندوز اجرا نمی‌شود.",
                "Bridge را از صفحه سرویس‌ها اجرا کنید و لاگ خطا را بررسی کنید.",
                TunnelFailureComponent.ReverseHandshake);
        }

        var connected = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        if (connected)
        {
            var portalSnapshot = await _vps.GetPortalStatusAsync(ct).ConfigureAwait(false);
            if (portalSnapshot.State != ServiceState.Running)
            {
                return Fail(DiagnosticId.ReverseTunnelConnectivity, "سرویس Portal روی VPS فعال نیست.",
                    "سرویس را از صفحه سرویس‌ها فعال کنید.",
                    TunnelFailureComponent.Routing);
            }

            var journal = await _ssh.RunCommandAsync(
                SafeCommand.JournalTail(WellKnown.PortalServiceName, 120), ct).ConfigureAwait(false);
            var text = (journal.Output + journal.Error).ToLowerInvariant();
            if (text.Contains("invalid user") || text.Contains("rejected") || text.Contains("authentication"))
            {
                return Fail(DiagnosticId.ReverseTunnelConnectivity,
                    "نشانه احراز هویت ناموفق VLESS در لاگ Portal دیده شد.",
                    "UUID دو سمت باید یکسان باشد؛ دوباره Deploy کنید تا یکسان‌سازی شود.",
                    TunnelFailureComponent.Uuid);
            }
        }

        return Pass(DiagnosticId.ReverseTunnelConnectivity,
            "پیش‌شرط‌های تونل برقرار است: TCP، TLS، Bridge و Portal فعال؛ بدون خطای احراز هویت.");
    }

    private async Task<DiagnosticResult> CheckEndToEndAsync(CancellationToken ct)
    {
        var connected = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        if (!connected)
        {
            return SkipNeedsSsh(DiagnosticId.EndToEndHttpTest);
        }

        var result = await _e2e.TestViaPortalAsync(ct).ConfigureAwait(false);
        return result.Success
            ? Pass(DiagnosticId.EndToEndHttpTest, result.Detail + " (کد " + result.HttpCode + ")")
            : new DiagnosticResult
            {
                Id = DiagnosticId.EndToEndHttpTest,
                Title = TitleOf(DiagnosticId.EndToEndHttpTest),
                Status = CheckStatus.Failed,
                Detail = result.Detail,
                Hint = result.FailureComponent switch
                {
                    TunnelFailureComponent.InternalServiceConnectivity => "سرور سرویس داخلی و شبکه دفتر را بررسی کنید.",
                    TunnelFailureComponent.Routing => "قانون مسیریابی tunnel→reverse در کانفیگ Portal را بررسی کنید (دوباره Deploy کنید).",
                    TunnelFailureComponent.Firewall => "قوانین فایروال Freedom در کانفیگ Bridge فقط CRM را مجاز می‌کنند — مقصد باید دقیقاً همان CRM باشد.",
                    _ => "آزمون‌های SSH/TCP/TLS/سرویس‌ها را بالاتر در همین صفحه اجرا کنید تا علت دقیق مشخص شود.",
                },
                TunnelComponent = result.FailureComponent,
            };
    }

    // ------------------------------------------------------------ helpers

    private enum CertAspect
    {
        Readability,
        Expiration,
        San,
        Matching,
    }

    private static DiagnosticId ForAspect(CertAspect aspect) => aspect switch
    {
        CertAspect.Readability => DiagnosticId.CertificateReadability,
        CertAspect.Expiration => DiagnosticId.CertificateExpiration,
        CertAspect.San => DiagnosticId.CertificateSanIpValidation,
        CertAspect.Matching => DiagnosticId.CertificateKeyMatching,
        _ => throw new ArgumentOutOfRangeException(nameof(aspect)),
    };

    private async Task<bool> EnsureConnectedAsync(CancellationToken ct)
    {
        if (_ssh.IsConnected)
        {
            return true;
        }

        try
        {
            var options = await BuildConnectOptionsAsync(ct).ConfigureAwait(false);
            await _ssh.ConnectAsync(options, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<SshConnectOptions> BuildConnectOptionsAsync(CancellationToken ct)
    {
        var s = _settings.Current;
        return new SshConnectOptions(
            s.Vps.Host,
            s.Vps.SshPort,
            s.Vps.SshUsername,
            s.Vps.AuthMode,
            await _secrets.GetSecretAsync("ssh-password", ct).ConfigureAwait(false),
            s.Vps.AuthMode == SshAuthMode.PrivateKey ? s.Vps.PrivateKeyPath : null,
            await _secrets.GetSecretAsync("ssh-key-passphrase", ct).ConfigureAwait(false),
            s.AcceptedHostFingerprintSha256);
    }

    private static DiagnosticId ForTarget(string target) => target switch
    {
        "CRM" => DiagnosticId.WindowsToInternalServiceConnection,
        _ => DiagnosticId.WindowsToPortalConnection,
    };

    private static string FirstLine(string text) => text.Split('\n', 2)[0].Trim();

    private static DiagnosticResult Pass(DiagnosticId id, string detail) => new()
    {
        Id = id,
        Title = TitleOf(id),
        Status = CheckStatus.Passed,
        Detail = detail,
    };

    private static DiagnosticResult Warn(DiagnosticId id, string detail, string? hint = null) => new()
    {
        Id = id,
        Title = TitleOf(id),
        Status = CheckStatus.Warning,
        Detail = detail,
        Hint = hint,
    };

    private static DiagnosticResult Fail(DiagnosticId id, string detail, string? hint = null, TunnelFailureComponent? component = null) => new()
    {
        Id = id,
        Title = TitleOf(id),
        Status = CheckStatus.Failed,
        Detail = detail,
        Hint = hint,
        TunnelComponent = component,
    };

    private static DiagnosticResult SkipNeedsSsh(DiagnosticId id) => new()
    {
        Id = id,
        Title = TitleOf(id),
        Status = CheckStatus.Skipped,
        Detail = "اتصال SSH برقرار نیست؛ این آزمون نیاز به SSH دارد.",
        Hint = "اولاً اتصال SSH را بررسی و درست کنید.",
    };

    private static string TitleOf(DiagnosticId id) => id switch
    {
        DiagnosticId.SshConnection => "اتصال SSH",
        DiagnosticId.HostKeyValidation => "اعتبارسنجی کلید میزبان",
        DiagnosticId.VpsOperatingSystem => "سیستم‌عامل VPS",
        DiagnosticId.VpsXrayVersion => "نسخه Xray سرور",
        DiagnosticId.WindowsXrayVersion => "نسخه Xray ویندوز",
        DiagnosticId.CertificateReadability => "خوانایی گواهی TLS",
        DiagnosticId.CertificateExpiration => "انقضای گواهی TLS",
        DiagnosticId.CertificateSanIpValidation => "SAN/IP گواهی",
        DiagnosticId.CertificateKeyMatching => "تطابق گواهی و کلید",
        DiagnosticId.TcpPortAvailability => "آزاد بودن پورت‌های TCP",
        DiagnosticId.WindowsToInternalServiceConnection => "اتصال ویندوز به سرویس داخلی",
        DiagnosticId.WindowsToPortalConnection => "اتصال ویندوز به Portal",
        DiagnosticId.PortalServiceStatus => "وضعیت سرویس Portal",
        DiagnosticId.BridgeTaskStatus => "وضعیت Task سرویس Bridge",
        DiagnosticId.XrayConfigurationValidation => "اعتبارسنجی کانفیگ Xray",
        DiagnosticId.ReverseTunnelConnectivity => "اتصال Reverse Tunnel",
        DiagnosticId.EndToEndHttpTest => "تست End-to-End (HTTP)",
        _ => id.ToString(),
    };
}
