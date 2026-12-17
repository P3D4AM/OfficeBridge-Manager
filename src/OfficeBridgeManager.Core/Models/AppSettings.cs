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

/// <summary>VPS (portal side) connection and deployment settings.</summary>
public sealed class VpsSettings
{
    public string Host { get; set; } = Core.Constants.WellKnown.DefaultVpsHost;

    public int SshPort { get; set; } = Core.Constants.WellKnown.DefaultSshPort;

    public string SshUsername { get; set; } = Core.Constants.WellKnown.DefaultSshUsername;

    public SshAuthMode AuthMode { get; set; } = SshAuthMode.Password;

    /// <summary>Local path of the SSH private key file (PrivateKey mode).</summary>
    public string? PrivateKeyPath { get; set; }

    /// <summary>Xray binary on the VPS (owned by x-ui, used read-only).</summary>
    public string XrayBinaryPath { get; set; } = Core.Constants.WellKnown.DefaultVpsXrayBinary;

    public string TlsCertificatePath { get; set; } = Core.Constants.WellKnown.DefaultTlsFullchain;

    public string TlsPrivateKeyPath { get; set; } = Core.Constants.WellKnown.DefaultTlsPrivateKey;

    /// <summary>Public VLESS+TLS port of the portal.</summary>
    public int PortalPort { get; set; } = Core.Constants.WellKnown.DefaultPortalPort;

    /// <summary>Loopback tunnel port on the VPS.</summary>
    public int LocalTunnelPort { get; set; } = Core.Constants.WellKnown.DefaultLocalTunnelPort;
}

/// <summary>Windows bridge (office side) settings.</summary>
public sealed class BridgeSettings
{
    /// <summary>Xray binary installed by v2rayN (read-only source for our copy).</summary>
    public string V2RayNXrayPath { get; set; } = Core.Constants.WellKnown.DefaultV2RayNXrayPath;

    /// <summary>CRM server inside the office LAN.</summary>
    public string CrmHost { get; set; } = Core.Constants.WellKnown.DefaultCrmHost;

    public int CrmPort { get; set; } = Core.Constants.WellKnown.DefaultCrmPort;
}

/// <summary>Root application settings (persisted as JSON, without secrets).</summary>
public sealed class AppSettings
{
    public VpsSettings Vps { get; set; } = new();

    public BridgeSettings Bridge { get; set; } = new();

    /// <summary>VLESS profile UUID — identical on both sides.</summary>
    public Guid ProfileUuid { get; set; } = Guid.NewGuid();

    /// <summary>SHA-256 fingerprint (base64) of the accepted VPS host key.</summary>
    public string? AcceptedHostFingerprintSha256 { get; set; }

    public ThemePreference Theme { get; set; } = ThemePreference.Dark;

    /// <summary>First-run wizard completion flag.</summary>
    public bool InitialSetupCompleted { get; set; }
}
