using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.App.ViewModels;

/// <summary>Card of one managed service (portal / bridge) on the services page.</summary>
public partial class ServiceCardViewModel : ObservableObject
{
    [ObservableProperty]
    private ServiceState _state = ServiceState.Unknown;

    [ObservableProperty]
    private string _stateText = "بررسی نشده";

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    private int? _pid;

    [ObservableProperty]
    private string? _statusText;

    [ObservableProperty]
    private string? _recentLog;

    [ObservableProperty]
    private bool _isBusy;

    public required ManagedServiceKind Kind { get; init; }

    public string Title => Kind == ManagedServiceKind.Portal
        ? "Portal — روی VPS"
        : "Bridge — روی ویندوز";
}

/// <summary>Services page: independent control of portal and bridge.</summary>
public partial class ServicesViewModel : ViewModelBase
{
    private readonly IVpsDeploymentService _vps;
    private readonly IBridgeDeploymentService _bridge;

    public ServiceCardViewModel Portal { get; } = new() { Kind = ManagedServiceKind.Portal };

    public ServiceCardViewModel Bridge { get; } = new() { Kind = ManagedServiceKind.Bridge };

    [ObservableProperty]
    private string? _bannerText;

    public ServicesViewModel(IVpsDeploymentService vps, IBridgeDeploymentService bridge)
    {
        _vps = vps;
        _bridge = bridge;
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        await RunBusyAsync("به‌روزرسانی وضعیت…", async ct =>
        {
            var portal = await _vps.GetPortalStatusAsync(ct);
            Apply(Portal, portal);
            var bridgeSnapshot = await _bridge.GetBridgeStatusAsync(ct);
            Apply(Bridge, bridgeSnapshot);
        });
    }

    [RelayCommand]
    private Task StartPortalAsync() => ControlAsync(ManagedServiceKind.Portal, ServiceAction.Start);

    [RelayCommand]
    private Task StopPortalAsync() => ControlAsync(ManagedServiceKind.Portal, ServiceAction.Stop);

    [RelayCommand]
    private Task RestartPortalAsync() => ControlAsync(ManagedServiceKind.Portal, ServiceAction.Restart);

    [RelayCommand]
    private Task EnablePortalAsync() => ControlAsync(ManagedServiceKind.Portal, ServiceAction.Enable);

    [RelayCommand]
    private Task DisablePortalAsync() => ControlAsync(ManagedServiceKind.Portal, ServiceAction.Disable);

    [RelayCommand]
    private Task StartBridgeAsync() => ControlAsync(ManagedServiceKind.Bridge, ServiceAction.Start);

    [RelayCommand]
    private Task StopBridgeAsync() => ControlAsync(ManagedServiceKind.Bridge, ServiceAction.Stop);

    [RelayCommand]
    private Task RestartBridgeAsync() => ControlAsync(ManagedServiceKind.Bridge, ServiceAction.Restart);

    [RelayCommand]
    private Task EnableBridgeAsync() => ControlAsync(ManagedServiceKind.Bridge, ServiceAction.Enable);

    [RelayCommand]
    private Task DisableBridgeAsync() => ControlAsync(ManagedServiceKind.Bridge, ServiceAction.Disable);

    private async Task ControlAsync(ManagedServiceKind kind, ServiceAction action)
    {
        var name = kind == ManagedServiceKind.Portal ? "Portal" : "Bridge";
        var actionText = action switch
        {
            ServiceAction.Start => "راه‌اندازی",
            ServiceAction.Stop => "توقف",
            ServiceAction.Restart => "راه‌اندازی مجدد",
            ServiceAction.Enable => "فعال‌سازی خودکار",
            ServiceAction.Disable => "غیرفعال‌سازی خودکار",
            _ => action.ToString(),
        };

        await RunBusyAsync($"{actionText} {name}…", async ct =>
        {
            ServiceControlResult result = kind == ManagedServiceKind.Portal
                ? await _vps.ControlPortalAsync(action, ct)
                : await _bridge.ControlBridgeAsync(action, ct);
            BannerText = result.Success
                ? result.Message
                : result.Message + (result.Detail is null ? string.Empty : Environment.NewLine + result.Detail);
            await RefreshAsync();
        });
    }

    private static void Apply(ServiceCardViewModel card, ServiceSnapshot snapshot)
    {
        card.State = snapshot.State;
        card.StateText = snapshot.State switch
        {
            ServiceState.Running => "در حال اجرا",
            ServiceState.Stopped => "متوقف",
            ServiceState.Failed => "خطا",
            ServiceState.Disabled => "غیرفعال",
            ServiceState.NotInstalled => "نصب‌نشده",
            _ => "نامشخص",
        };
        card.Enabled = snapshot.Enabled;
        card.Pid = snapshot.Pid;
        card.StatusText = snapshot.StatusText ?? snapshot.Description;
        card.RecentLog = snapshot.RecentLog;
    }
}
