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

    /// <summary>
    /// Repairs settings loaded from old, incomplete or hand-edited JSON files.
    /// System.Text.Json does not enforce non-nullable reference types, so a
    /// file containing <c>"vps": null</c> deserializes with a null section and
    /// a null string can reach non-nullable properties; null sections must
    /// never reach the UI or the orchestrator. Existing (valid) user values
    /// are preserved — only missing/null members fall back to defaults.
    /// </summary>
    public void Normalize()
    {
        Vps ??= new VpsSettings();
        Bridge ??= new BridgeSettings();

        Vps.Host = DefaultIfEmpty(Vps.Host, Constants.WellKnown.DefaultVpsHost);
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
        Vps.TlsCertificatePath = DefaultIfEmpty(Vps.TlsCertificatePath, Constants.WellKnown.DefaultTlsFullchain);
        Vps.TlsPrivateKeyPath = DefaultIfEmpty(Vps.TlsPrivateKeyPath, Constants.WellKnown.DefaultTlsPrivateKey);
        if (Vps.PortalPort <= 0)
        {
            Vps.PortalPort = Constants.WellKnown.DefaultPortalPort;
        }

        if (Vps.LocalTunnelPort <= 0)
        {
            Vps.LocalTunnelPort = Constants.WellKnown.DefaultLocalTunnelPort;
        }

        Bridge.V2RayNXrayPath = DefaultIfEmpty(Bridge.V2RayNXrayPath, Constants.WellKnown.DefaultV2RayNXrayPath);
        Bridge.CrmHost = DefaultIfEmpty(Bridge.CrmHost, Constants.WellKnown.DefaultCrmHost);
        if (Bridge.CrmPort <= 0)
        {
            Bridge.CrmPort = Constants.WellKnown.DefaultCrmPort;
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

    private static string DefaultIfEmpty(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value;
}
