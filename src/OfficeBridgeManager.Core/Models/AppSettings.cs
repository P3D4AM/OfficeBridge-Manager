namespace OfficeBridgeManager.Core.Models;

/// <summary>SSH authentication mode towards the VPS.</summary>
public enum SshAuthMode
{
    Password,
    PrivateKey,
}

/// <summary>Visual theme of the application.</summary>
public enum ThemePreference
{
    System,
    Light,
    Dark,
}

/// <summary>
/// How the office access link is established on the VPS side.
/// v0.1.0 behaviour (a dedicated portal) stays fully supported.
/// </summary>
public enum IntegrationMode
{
    /// <summary>Dedicated Reverse Portal with its own inbound (the v0.1.0 mode).</summary>
    DedicatedPortal,

    /// <summary>Reuse the existing Sanaei / X-UI inbound of the current users.</summary>
    SanaeiIntegration,
}

/// <summary>VPS (portal side) connection and deployment settings.</summary>
public sealed class VpsSettings
{
    /// <summary>Public address of the user's own VPS — NO product default (privacy).</summary>
    public string Host { get; set; } = string.Empty;

    public int SshPort { get; set; } = Core.Constants.WellKnown.DefaultSshPort;

    public string SshUsername { get; set; } = Core.Constants.WellKnown.DefaultSshUsername;

    public SshAuthMode AuthMode { get; set; } = SshAuthMode.Password;

    /// <summary>Local path of the SSH private key file (PrivateKey mode).</summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>Xray binary on the VPS (owned by x-ui, used read-only).</summary>
    public string XrayBinaryPath { get; set; } = Core.Constants.WellKnown.DefaultVpsXrayBinary;

    /// <summary>TLS certificate of the dedicated portal — user-supplied, no default.</summary>
    public string TlsCertificatePath { get; set; } = string.Empty;

    public string TlsPrivateKeyPath { get; set; } = string.Empty;

    /// <summary>Public VLESS+TLS port of the dedicated portal.</summary>
    public int PortalPort { get; set; } = Core.Constants.WellKnown.DefaultPortalPort;

    /// <summary>Loopback tunnel port on the VPS.</summary>
    public int LocalTunnelPort { get; set; } = Core.Constants.WellKnown.DefaultLocalTunnelPort;

    /// <summary>Caddyfile to manage (verified on the VPS; standard path by default).</summary>
    public string CaddyfilePath { get; set; } = Core.Constants.WellKnown.CaddyDefaultCaddyfilePath;
}

/// <summary>Windows bridge (office side) settings.</summary>
public sealed class BridgeSettings
{
    /// <summary>Xray binary installed by v2rayN (read-only source for our copy).</summary>
    public string V2RayNXrayPath { get; set; } = Core.Constants.WellKnown.DefaultV2RayNXrayPath;

    /// <summary>
    /// Internal service (office LAN) the bridge forwards to — user-supplied.
    /// Renamed from CrmHost in v0.2.0; old files migrate transparently.
    /// </summary>
    public string TargetHost { get; set; } = string.Empty;

    public int TargetPort { get; set; }
}

/// <summary>Sanaei / X-UI integration settings (v0.2.0).</summary>
public sealed class IntegrationSettings
{
    public IntegrationMode Mode { get; set; } = IntegrationMode.DedicatedPortal;

    /// <summary>Public domain routed through the users' existing inbound — user-supplied.</summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>Tag of the Sanaei inbound the current users connect to.</summary>
    public string? SelectedInboundTag { get; set; }

    /// <summary>Loopback HTTPS port of the internal Caddy listener.</summary>
    public int InternalHttpsPort { get; set; } = Core.Constants.WellKnown.CaddyInternalHttpsPort;
}

/// <summary>Root application settings (persisted as JSON, without secrets).</summary>
public sealed class AppSettings
{
    public VpsSettings Vps { get; set; } = new();

    public BridgeSettings Bridge { get; set; } = new();

    public IntegrationSettings Integration { get; set; } = new();

    /// <summary>VLESS profile UUID — identical on both sides (dedicated portal mode).</summary>
    public Guid ProfileUuid { get; set; } = Guid.NewGuid();

    /// <summary>SHA-256 fingerprint (base64) of the accepted VPS host key.</summary>
    public string? AcceptedHostFingerprintSha256 { get; set; }

    public ThemePreference Theme { get; set; } = ThemePreference.Dark;

    /// <summary>First-run wizard completion flag.</summary>
    public bool InitialSetupCompleted { get; set; }

    /// <summary>
    /// Repairs settings loaded from old, incomplete or hand-edited JSON files.
    /// System.Text.Json does not enforce non-nullable reference types, so a
    /// file containing <c>"vps": null</c> deserializes with a null section and
    /// a null string can reach non-nullable properties; null sections must
    /// never reach the UI or the orchestrator. Existing (valid) user values
    /// are preserved — only missing/null members fall back to defaults.
    /// Privacy rule: personal values (host, domain, internal service, TLS
    /// paths) have NO fallback — they intentionally stay empty so the wizard
    /// collects them from the user.
    /// </summary>
    public void Normalize()
    {
        Vps ??= new VpsSettings();
        Bridge ??= new BridgeSettings();
        Integration ??= new IntegrationSettings();

        Vps.Host = Trim(Vps.Host);
        if (Vps.SshPort <= 0)
        {
            Vps.SshPort = Constants.WellKnown.DefaultSshPort;
        }

        Vps.SshUsername = DefaultIfEmpty(Vps.SshUsername, Constants.WellKnown.DefaultSshUsername);
        if (!Enum.IsDefined(Vps.AuthMode))
        {
            Vps.AuthMode = SshAuthMode.Password;
        }

        Vps.XrayBinaryPath = DefaultIfEmpty(Vps.XrayBinaryPath, Constants.WellKnown.DefaultVpsXrayBinary);
        Vps.CaddyfilePath = DefaultIfEmpty(Vps.CaddyfilePath, Constants.WellKnown.CaddyDefaultCaddyfilePath);
        Vps.TlsCertificatePath = Trim(Vps.TlsCertificatePath);
        Vps.TlsPrivateKeyPath = Trim(Vps.TlsPrivateKeyPath);
        if (Vps.PortalPort <= 0)
        {
            Vps.PortalPort = Constants.WellKnown.DefaultPortalPort;
        }

        if (Vps.LocalTunnelPort <= 0)
        {
            Vps.LocalTunnelPort = Constants.WellKnown.DefaultLocalTunnelPort;
        }

        Bridge.V2RayNXrayPath = DefaultIfEmpty(Bridge.V2RayNXrayPath, Constants.WellKnown.DefaultV2RayNXrayPath);
        Bridge.TargetHost = Trim(Bridge.TargetHost);
        if (!Enum.IsDefined(Integration.Mode))
        {
            Integration.Mode = IntegrationMode.DedicatedPortal;
        }

        Integration.Domain = Trim(Integration.Domain);
        Integration.SelectedInboundTag = Trim(Integration.SelectedInboundTag);
        if (Integration.InternalHttpsPort <= 0)
        {
            Integration.InternalHttpsPort = Constants.WellKnown.CaddyInternalHttpsPort;
        }


        if (!Enum.IsDefined(Theme))
        {
            Theme = ThemePreference.Dark;
        }

        if (ProfileUuid == Guid.Empty)
        {
            ProfileUuid = Guid.NewGuid();
        }
    }

    private static string Trim(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? string.Empty : trimmed;
    }

    private static string DefaultIfEmpty(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value;
}
