using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.App.Services;
using System.Windows;

namespace OfficeBridgeManager.App.ViewModels;

/// <summary>Live status card shown on the dashboard grid.</summary>
public partial class StatusCardViewModel : ObservableObject
{
    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _detail = "بررسی نشده";

    [ObservableProperty]
    private CheckStatus _state = CheckStatus.NotRun;

    [ObservableProperty]
    private string _lastCheckedText = "—";

    [ObservableProperty]
    private string _hint = string.Empty;

    public string StateText => State switch
    {
        CheckStatus.Passed => "نرمال",
        CheckStatus.Warning => "هشدار",
        CheckStatus.Failed => "خطا",
        CheckStatus.Running => "در حال بررسی",
        CheckStatus.Skipped => "در دسترس نیست",
        _ => "بررسی نشده",
    };
}

/// <summary>
/// Dashboard: whole-link health at a glance. v0.2.0: every component of the
/// architecture has its own card (13 cards) — the Sanaei-integration ones
/// honestly show "در دسترس نیست" while the dedicated-portal mode is selected.
/// </summary>
public partial class DashboardViewModel : ViewModelBase
{
    private readonly IDiagnosticsService _diagnostics;
    private readonly IVpsDeploymentService _vps;
    private readonly IBridgeDeploymentService _bridge;
    private readonly IEndToEndTester _e2e;
    private readonly ICertificateInspector _certificates;
    private readonly ISshService _ssh;
    private readonly ISettingsService _settings;
    private readonly IReportService _reports;
    private readonly ISanaeiService _sanaei;
    private readonly ICaddyService _caddy;
    private readonly IFirewallService _firewall;
    private readonly IDomainCheckService _domainCheck;
    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;

    public ObservableCollection<StatusCardViewModel> Cards { get; } = new();

    [ObservableProperty]
    private string? _bannerText;

    [ObservableProperty]
    private bool _bannerIsError;

    public bool HasBanner => BannerText is not null;

    public DashboardViewModel(
        IDiagnosticsService diagnostics,
        IVpsDeploymentService vps,
        IBridgeDeploymentService bridge,
        IEndToEndTester e2e,
        ICertificateInspector certificates,
        ISshService ssh,
        ISettingsService settings,
        IReportService reports,
        ISanaeiService sanaei,
        ICaddyService caddy,
        IFirewallService firewall,
        IDomainCheckService domainCheck)
    {
        _diagnostics = diagnostics;
        _vps = vps;
        _bridge = bridge;
        _e2e = e2e;
        _certificates = certificates;
        _ssh = ssh;
        _settings = settings;
        _reports = reports;
        _sanaei = sanaei;
        _caddy = caddy;
        _firewall = firewall;
        _domainCheck = domainCheck;

        // The 13 components of the v0.2.0 architecture, in order.
        Cards.Add(new StatusCardViewModel { Title = "اتصال SSH به VPS" });                        // 0
        Cards.Add(new StatusCardViewModel { Title = "سرویس Xray Portal" });                       // 1
        Cards.Add(new StatusCardViewModel { Title = "Xray Bridge ویندوز" });                       // 2
        Cards.Add(new StatusCardViewModel { Title = "Task Scheduler" });                           // 3
        Cards.Add(new StatusCardViewModel { Title = "یکپارچه‌سازی سنایی (پنل)" });                 // 4
        Cards.Add(new StatusCardViewModel { Title = "Inbound انتخاب‌شده" });                       // 5
        Cards.Add(new StatusCardViewModel { Title = "Outbound و Routing سنایی" });                 // 6
        Cards.Add(new StatusCardViewModel { Title = "Caddy" });                                    // 7
        Cards.Add(new StatusCardViewModel { Title = "گواهی TLS داخلی" });                          // 8
        Cards.Add(new StatusCardViewModel { Title = "فایروال IPv4 (443)" });                       // 9
        Cards.Add(new StatusCardViewModel { Title = "فایروال IPv6 (443)" });                       // 10
        Cards.Add(new StatusCardViewModel { Title = "قوانین دائمی فایروال" });                     // 11
        Cards.Add(new StatusCardViewModel { Title = "سرویس داخلی و End-to-End" });                // 12
    }

    public Func<Task>? DeployRequested { get; set; }

    [RelayCommand]
    private Task CheckHealthAsync() => RunBusyAsync("بررسی سلامت کل سیستم…", RunHealthCheckAsync);

    private async Task RunHealthCheckAsync(CancellationToken ct)
    {
        BannerText = null;
        foreach (var card in Cards)
        {
            card.State = CheckStatus.Running;
            card.Detail = "در حال بررسی…";
        }

        var integrationMode = _settings.Current.Integration.Mode == IntegrationMode.SanaeiIntegration;

        // 0 — SSH.
        await Card(0, async () =>
        {
            var result = await _diagnostics.RunAsync(DiagnosticId.SshConnection, ct);
            return (result.Status, result.Detail ?? string.Empty, result.Hint ?? string.Empty);
        }).ConfigureAwait(true);

        // 1 — Xray Portal service.
        await Card(1, async () =>
        {
            var result = await _diagnostics.RunAsync(DiagnosticId.PortalServiceStatus, ct);
            return (result.Status, result.Detail ?? string.Empty, result.Hint ?? string.Empty);
        }).ConfigureAwait(true);

        // 2 — Windows bridge.
        await Card(2, async () =>
        {
            var result = await _diagnostics.RunAsync(DiagnosticId.BridgeTaskStatus, ct);
            return (result.Status, result.Detail ?? string.Empty, result.Hint ?? string.Empty);
        }).ConfigureAwait(true);

        // 3 — Task Scheduler.
        await Card(3, async () =>
        {
            var snapshot = await _bridge.GetBridgeStatusAsync(ct);
            return snapshot.Enabled
                ? (CheckStatus.Passed, "Task «OfficeBridge» ثبت است (اجرای خودکار در Startup).", string.Empty)
                : (CheckStatus.Failed, "Task «OfficeBridge» ثبت نشده است.", "ویزارد راه‌اندازی اولیه را اجرا کنید.");
        }).ConfigureAwait(true);

        if (!integrationMode)
        {
            // Dedicated-portal mode: the integration-specific components are
            // honestly reported as not applicable — never silently skipped.
            for (var index = 4; index <= 8; index++)
            {
                await Card(index, () => Task.FromResult((
                    CheckStatus.Skipped,
                    "در حالت Portal اختصاصی این جزء به کار نمی‌آید.",
                    "برای استفاده از این بخش، حالت یکپارچه‌سازی سنایی را در ویزارد انتخاب کنید."))).ConfigureAwait(true);
            }
        }
        else
        {
            // 4 — Sanaei panel detection.
            await Card(4, async () =>
            {
                var snapshot = await _sanaei.DetectAsync(ct);
                var status = snapshot.Support switch
                {
                    SanaeiSupport.Supported => CheckStatus.Passed,
                    SanaeiSupport.Unverified => CheckStatus.Warning,
                    _ => CheckStatus.Failed,
                };
                var detail = "پنل: " + (snapshot.PanelVersion ?? "ناشناخته")
                    + " — Xray: " + (snapshot.XrayCoreVersion ?? "ناشناخته");
                return (status, detail, snapshot.Detail ?? string.Empty);
            }).ConfigureAwait(true);

            // 5 — selected inbound.
            await Card(5, async () =>
            {
                var snapshot = await _sanaei.DetectAsync(ct);
                var tag = _settings.Current.Integration.SelectedInboundTag;
                var match = snapshot.Inbounds.FirstOrDefault(i =>
                    string.Equals(i.Tag, tag, StringComparison.Ordinal) && i.Enable);
                return match is not null
                    ? (CheckStatus.Passed, $"Inbound «{match.Tag}» فعال است (پورت {match.Port} — {match.ClientCount} کاربر).", string.Empty)
                    : (CheckStatus.Failed, "Inbound انتخاب‌شده در پنل موجود یا فعال نیست.", "ویزارد را دوباره اجرا و Inbound را انتخاب کنید.");
            }).ConfigureAwait(true);

            // 6 — outbound + routing presence in the template.
            await Card(6, async () =>
            {
                var snapshot = await _sanaei.DetectAsync(ct);
                var template = snapshot.TemplateJson ?? string.Empty;
                var hasOutbound = template.Contains("\"" + Core.Constants.WellKnown.SanaeiOutboundTag + "\"", StringComparison.Ordinal);
                var hasRule = template.Contains("full:" + _settings.Current.Integration.Domain, StringComparison.Ordinal);
                var status = hasOutbound && hasRule ? CheckStatus.Passed : CheckStatus.Warning;
                var detail = hasOutbound && hasRule
                    ? "Outbound «" + Core.Constants.WellKnown.SanaeiOutboundTag + "» و قانون مسیریابی دامنه در قالب پنل موجود است."
                    : "Outbound یا قانون مسیریابی هنوز در قالب پنل اعمال نشده است.";
                return (status, detail, string.Empty);
            }).ConfigureAwait(true);

            // 7 — Caddy.
            await Card(7, async () =>
            {
                var snapshot = await _caddy.DetectAsync(ct);
                if (!snapshot.Installed)
                {
                    return (CheckStatus.Failed, "Caddy روی VPS نصب نیست.", string.Empty);
                }

                var state = snapshot.OurBlocksPresent ? CheckStatus.Passed : CheckStatus.Warning;
                var detail = "نسخه: " + snapshot.Version + " — Caddyfile: " + snapshot.CaddyfilePath
                    + (snapshot.OurBlocksPresent ? " (بلوک مدیریت‌شده موجود است)" : " (بلوک مدیریت‌شده هنوز اعمال نشده)");
                return (state, detail, string.Empty);
            }).ConfigureAwait(true);

            // 8 — internal TLS certificate.
            await Card(8, async () =>
            {
                var cert = await _caddy.InspectInternalCertificateAsync(ct);
                var status = cert.ListenerReachable
                    ? (cert.DaysRemaining > 14 ? CheckStatus.Passed : CheckStatus.Warning)
                    : CheckStatus.Failed;
                return (status, cert.Detail ?? string.Empty, string.Empty);
            }).ConfigureAwait(true);
        }

        // 9/10/11 — firewall (independent of the integration mode).
        var firewallState = await SafeFirewallStateAsync(ct);
        await Card(9, () => Task.FromResult(firewallState.Ipv4
            ? ((CheckStatus)(int)CheckStatus.Passed, "قاعده مسدودسازی 443 در IPv4 فعال است.", string.Empty)
            : ((CheckStatus)(int)CheckStatus.Warning, "قاعده مسدودسازی 443 در IPv4 فعال نیست.", "عملیات فایروال را در ویزارد اعمال کنید."))).ConfigureAwait(true);
        await Card(10, () => Task.FromResult(firewallState.Ipv6
            ? ((CheckStatus)(int)CheckStatus.Passed, "قاعده مسدودسازی 443 در IPv6 فعال است.", string.Empty)
            : ((CheckStatus)(int)CheckStatus.Warning, "قاعده مسدودسازی 443 در IPv6 فعال نیست.", "عملیات فایروال را در ویزارد اعمال کنید."))).ConfigureAwait(true);
        await Card(11, () => Task.FromResult(firewallState.Persisted
            ? ((CheckStatus)(int)CheckStatus.Passed, "قوانین در rules.v4/rules.v6 ذخیره شده‌اند (بعد از ری‌بوت باقی می‌مانند).", string.Empty)
            : ((CheckStatus)(int)CheckStatus.Failed, "قوانین به‌صورت دائمی ذخیره نشده‌اند.", "netfilter-persistent save را اجرا کنید (ویزارد این کار را می‌کند)."))).ConfigureAwait(true);

        // 12 — internal service + end-to-end.
        await Card(12, async () =>
        {
            var internalService = await _diagnostics.RunAsync(DiagnosticId.WindowsToInternalServiceConnection, ct);
            if (internalService.Status != CheckStatus.Passed)
            {
                return (internalService.Status, "سرویس داخلی: " + (internalService.Detail ?? string.Empty), internalService.Hint ?? string.Empty);
            }

            var e2e = await _diagnostics.RunAsync(DiagnosticId.EndToEndHttpTest, ct);
            return (e2e.Status, "سرویس داخلی در دسترس است. " + (e2e.Detail ?? string.Empty), e2e.Hint ?? string.Empty);
        }).ConfigureAwait(true);
    }

    private async Task<(bool Ipv4, bool Ipv6, bool Persisted)> SafeFirewallStateAsync(CancellationToken ct)
    {
        try
        {
            var state = await _firewall.GetRuleStateAsync(ct);
            return (state.Ipv4RulePresent, state.Ipv6RulePresent, state.PersistedIpv4 && state.PersistedIpv6);
        }
        catch (Exception)
        {
            return (false, false, false);
        }
    }

    [RelayCommand]
    private Task StartLinkAsync() => RunBusyAsync("راه‌اندازی ارتباط…", async ct =>
    {
        BannerText = null;
        var portal = await _vps.ControlPortalAsync(ServiceAction.Start, ct);
        var bridgeResult = await _bridge.ControlBridgeAsync(ServiceAction.Start, ct);
        var e2e = await _e2e.TestViaPortalAsync(ct);
        BannerIsError = !(portal.Success && bridgeResult.Success && e2e.Success);
        BannerText = (portal.Success ? "Portal: فعال. " : "Portal: " + portal.Message + " ")
            + (bridgeResult.Success ? "Bridge: فعال. " : "Bridge: " + bridgeResult.Message + " ")
            + (e2e.Success ? "تست End-to-End موفق." : "تست End-to-End ناموفق — صفحه تشخیص را اجرا کنید.");
    });

    [RelayCommand]
    private Task StopLinkAsync() => RunBusyAsync("توقف ارتباط…", async ct =>
    {
        BannerText = null;
        var bridgeResult = await _bridge.ControlBridgeAsync(ServiceAction.Stop, ct);
        var portal = await _vps.ControlPortalAsync(ServiceAction.Stop, ct);
        BannerIsError = false;
        BannerText = (bridgeResult.Success ? "Bridge متوقف شد. " : bridgeResult.Message + " ")
            + (portal.Success ? "Portal متوقف شد." : portal.Message);
    });

    [RelayCommand]
    private Task RestartLinkAsync() => RunBusyAsync("راه‌اندازی مجدد…", async ct =>
    {
        BannerText = null;
        var bridgeResult = await _bridge.ControlBridgeAsync(ServiceAction.Restart, ct);
        var portal = await _vps.ControlPortalAsync(ServiceAction.Restart, ct);
        BannerIsError = !(portal.Success && bridgeResult.Success);
        BannerText = "راه‌اندازی مجدد انجام شد: " + bridgeResult.Message + " " + portal.Message;
    });

    [RelayCommand]
    private void OpenReports()
    {
        UiNavigator.Navigate("Reports");
    }

    [RelayCommand]
    private Task StartWizardAsync()
    {
        UiNavigator.Navigate("Wizard");
        return Task.CompletedTask;
    }

    private async Task Card(int index, Func<Task<(CheckStatus Status, string Detail, string Hint)>> probe)
    {
        try
        {
            var (status, detail, hint) = await probe();
            await _dispatcher.InvokeAsync(() =>
            {
                var card = Cards[index];
                card.State = status;
                card.Detail = detail;
                card.Hint = hint;
                card.LastCheckedText = NowText();
            });
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                var card = Cards[index];
                card.State = CheckStatus.Failed;
                card.Detail = ex.Message;
                card.LastCheckedText = NowText();
            });
        }
    }

    private static string NowText()
        => DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
}
