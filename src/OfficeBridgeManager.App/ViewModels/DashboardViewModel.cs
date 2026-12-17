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

/// <summary>Dashboard: whole-link health at a glance.</summary>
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
        IReportService reports)
    {
        _diagnostics = diagnostics;
        _vps = vps;
        _bridge = bridge;
        _e2e = e2e;
        _certificates = certificates;
        _ssh = ssh;
        _settings = settings;
        _reports = reports;

        Cards.Add(new StatusCardViewModel { Title = "اتصال SSH به VPS" });
        Cards.Add(new StatusCardViewModel { Title = "سرویس Xray Portal" });
        Cards.Add(new StatusCardViewModel { Title = "Xray Bridge ویندوز" });
        Cards.Add(new StatusCardViewModel { Title = "Task Scheduler" });
        Cards.Add(new StatusCardViewModel { Title = "اتصال CRM" });
        Cards.Add(new StatusCardViewModel { Title = "گواهی TLS" });
        Cards.Add(new StatusCardViewModel { Title = "تست End-to-End" });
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

        await Card(0, async () =>
        {
            var result = await _diagnostics.RunAsync(DiagnosticId.SshConnection, ct);
            return (result.Status, result.Detail ?? string.Empty, result.Hint ?? string.Empty);
        }).ConfigureAwait(true);

        await Card(1, async () =>
        {
            var result = await _diagnostics.RunAsync(DiagnosticId.PortalServiceStatus, ct);
            return (result.Status, result.Detail ?? string.Empty, result.Hint ?? string.Empty);
        }).ConfigureAwait(true);

        await Card(2, async () =>
        {
            var result = await _diagnostics.RunAsync(DiagnosticId.BridgeTaskStatus, ct);
            return (result.Status, result.Detail ?? string.Empty, result.Hint ?? string.Empty);
        }).ConfigureAwait(true);

        await Card(3, async () =>
        {
            var snapshot = await _bridge.GetBridgeStatusAsync(ct);
            return snapshot.Enabled
                ? (CheckStatus.Passed, "Task «OfficeBridge» ثبت است (اجرای خودکار در Startup).", string.Empty)
                : (CheckStatus.Failed, "Task «OfficeBridge» ثبت نشده است.", "ویزارد راه‌اندازی اولیه را اجرا کنید.");
        }).ConfigureAwait(true);

        await Card(4, async () =>
        {
            var result = await _diagnostics.RunAsync(DiagnosticId.WindowsToCrmConnection, ct);
            return (result.Status, result.Detail ?? string.Empty, result.Hint ?? string.Empty);
        }).ConfigureAwait(true);

        await Card(5, async () =>
        {
            var result = await _diagnostics.RunAsync(DiagnosticId.CertificateExpiration, ct);
            return (result.Status, result.Detail ?? string.Empty, result.Hint ?? string.Empty);
        }).ConfigureAwait(true);

        await Card(6, async () =>
        {
            var result = await _diagnostics.RunAsync(DiagnosticId.EndToEndHttpTest, ct);
            return (result.Status, result.Detail ?? string.Empty, result.Hint ?? string.Empty);
        }).ConfigureAwait(true);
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
