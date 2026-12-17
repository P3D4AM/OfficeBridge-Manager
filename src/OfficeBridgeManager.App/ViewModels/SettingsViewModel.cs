using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.App.ViewModels;

/// <summary>Settings page: everything editable, secrets via DPAPI.</summary>
public partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsService _settings;
    private readonly ISecretStore _secrets;

    public SettingsViewModel(ISettingsService settings, ISecretStore secrets)
    {
        _settings = settings;
        _secrets = secrets;

        var current = settings.Current;
        VpsHost = current.Vps.Host;
        SshPort = current.Vps.SshPort;
        SshUsername = current.Vps.SshUsername;
        AuthMode = current.Vps.AuthMode;
        PrivateKeyPath = current.Vps.PrivateKeyPath ?? string.Empty;
        VpsXrayBinaryPath = current.Vps.XrayBinaryPath;
        TlsCertificatePath = current.Vps.TlsCertificatePath;
        TlsPrivateKeyPath = current.Vps.TlsPrivateKeyPath;
        PortalPort = current.Vps.PortalPort;
        LocalTunnelPort = current.Vps.LocalTunnelPort;
        V2RayNXrayPath = current.Bridge.V2RayNXrayPath;
        CrmHost = current.Bridge.CrmHost;
        CrmPort = current.Bridge.CrmPort;
        Theme = current.Theme;
        FingerprintText = current.AcceptedHostFingerprintSha256 ?? "—";
    }

    // ----- VPS / SSH
    [ObservableProperty] private string _vpsHost = string.Empty;
    [ObservableProperty] private int _sshPort;
    [ObservableProperty] private string _sshUsername = string.Empty;
    [ObservableProperty] private SshAuthMode _authMode;
    [ObservableProperty] private string _sshPassword = string.Empty;
    [ObservableProperty] private string _privateKeyPath = string.Empty;
    [ObservableProperty] private string _sshKeyPassphrase = string.Empty;

    // ----- VPS deployment
    [ObservableProperty] private string _vpsXrayBinaryPath = string.Empty;
    [ObservableProperty] private string _tlsCertificatePath = string.Empty;
    [ObservableProperty] private string _tlsPrivateKeyPath = string.Empty;
    [ObservableProperty] private int _portalPort;
    [ObservableProperty] private int _localTunnelPort;

    // ----- Bridge / CRM
    [ObservableProperty] private string _v2RayNXrayPath = string.Empty;
    [ObservableProperty] private string _crmHost = string.Empty;
    [ObservableProperty] private int _crmPort;

    // ----- Look
    [ObservableProperty] private ThemePreference _theme;

    [ObservableProperty]
    private string? _bannerText;

    [ObservableProperty]
    private bool _bannerIsError;

    [ObservableProperty]
    private string _fingerprintText = "—";

    public Array AuthModes => Enum.GetValues<SshAuthMode>();

    public Array Themes => Enum.GetValues<ThemePreference>();

    public string ThemeText => Theme switch
    {
        ThemePreference.Light => "روشن",
        ThemePreference.Dark => "تاریک",
        _ => "هماهنگ با سیستم",
    };

    partial void OnThemeChanged(ThemePreference value)
    {
        global::OfficeBridgeManager.App.App.ApplyTheme(value, applyLibraryTheme: true);
        OnPropertyChanged(nameof(ThemeText));
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var current = _settings.Current;
        current.Vps.Host = VpsHost.Trim();
        current.Vps.SshPort = SshPort;
        current.Vps.SshUsername = SshUsername.Trim();
        current.Vps.AuthMode = AuthMode;
        current.Vps.PrivateKeyPath = string.IsNullOrWhiteSpace(PrivateKeyPath) ? null : PrivateKeyPath.Trim();
        current.Vps.XrayBinaryPath = VpsXrayBinaryPath.Trim();
        current.Vps.TlsCertificatePath = TlsCertificatePath.Trim();
        current.Vps.TlsPrivateKeyPath = TlsPrivateKeyPath.Trim();
        current.Vps.PortalPort = PortalPort;
        current.Vps.LocalTunnelPort = LocalTunnelPort;
        current.Bridge.V2RayNXrayPath = V2RayNXrayPath.Trim();
        current.Bridge.CrmHost = CrmHost.Trim();
        current.Bridge.CrmPort = CrmPort;
        current.Theme = Theme;

        var errors = Validators.ValidateSettings(current);
        if (errors.Count > 0)
        {
            BannerIsError = true;
            BannerText = "تنظیمات ذخیره نشد:" + Environment.NewLine + string.Join(Environment.NewLine, errors);
            return;
        }

        await RunBusyAsync("ذخیره تنظیمات…", async ct =>
        {
            await _settings.SaveAsync(current, ct);

            // Secrets only when the user typed something new (empty = keep current).
            if (!string.IsNullOrEmpty(SshPassword))
            {
                await _secrets.SaveSecretAsync("ssh-password", SshPassword, ct);
            }

            if (!string.IsNullOrEmpty(SshKeyPassphrase))
            {
                await _secrets.SaveSecretAsync("ssh-key-passphrase", SshKeyPassphrase, ct);
            }

            BannerIsError = false;
            BannerText = "تنظیمات ذخیره شد. رمز عبور/پس‌عبارت فقط رمزنگاری‌شده (DPAPI) نگه داشته می‌شود.";
        });
    }

    [RelayCommand]
    private async Task ResetFingerprintAsync()
    {
        await RunBusyAsync("پاک‌کردن اثر انگشت…", async ct =>
        {
            var current = _settings.Current;
            current.AcceptedHostFingerprintSha256 = null;
            await _settings.SaveAsync(current, ct);
            FingerprintText = "—";
            BannerIsError = false;
            BannerText = "اثر انگشت پاک شد؛ در اتصال بعدی از شما پرسیده می‌شود.";
        });
    }
}
