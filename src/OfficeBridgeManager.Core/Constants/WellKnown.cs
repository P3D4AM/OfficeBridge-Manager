namespace OfficeBridgeManager.Core.Constants;

/// <summary>
/// Fixed, well-known values of the OfficeBridge deployment topology.
/// These values mirror the proven manual setup and must stay stable.
/// </summary>
public static class WellKnown
{
    public const string ProductName = "OfficeBridge Manager";

    /// <summary>Root folder name under ProgramData.</summary>
    public const string ProgramDataFolderName = "OfficeBridge";

    // ---- Windows bridge (local machine) ----
    /// <summary>Scheduled-task name that starts the bridge at boot.</summary>
    public const string BridgeTaskName = "OfficeBridge";

    /// <summary>File name of the bridge Xray configuration.</summary>
    public const string BridgeConfigFileName = "office-bridge.json";

    /// <summary>File name of the copied, dedicated Xray binary.</summary>
    public const string BridgeXrayFileName = "xray.exe";

    /// <summary>Default Xray binary shipped with v2rayN Desktop.</summary>
    public const string DefaultV2RayNXrayPath = @"C:\Program Files\v2rayN Desktop\bin\xray\xray.exe";

    // ---- VPS (portal side) ----
    public const string DefaultVpsHost = "85.9.106.5";
    public const int DefaultSshPort = 22;
    public const string DefaultSshUsername = "root";

    /// <summary>Dedicated systemd service of the portal (never shared with x-ui).</summary>
    public const string PortalServiceName = "xray-office-portal";

    /// <summary>Directory holding the portal configuration (OfficeBridge-owned).</summary>
    public const string RemoteConfigDir = "/etc/xray-office";

    public const string RemotePortalConfigPath = "/etc/xray-office/portal.json";

    public const string RemotePortalUnitPath = "/etc/systemd/system/xray-office-portal.service";

    /// <summary>Log directory of the portal Xray instance.</summary>
    public const string RemoteLogDir = "/var/log/xray-office";

    /// <summary>Xray binary owned by x-ui — used read-only.</summary>
    public const string DefaultVpsXrayBinary = "/usr/local/x-ui/bin/xray-linux-amd64";

    // TLS material — stable symlinks (renewal may change the target, not the link).
    public const string DefaultTlsFullchain = "/root/cert/ip/fullchain.pem";
    public const string DefaultTlsPrivateKey = "/root/cert/ip/privkey.pem";

    // ---- Ports ----
    /// <summary>Public VLESS+TLS inbound port on the VPS.</summary>
    public const int DefaultPortalPort = 2443;

    /// <summary>Local (loopback) tunnel port on the VPS.</summary>
    public const int DefaultLocalTunnelPort = 18080;

    // ---- CRM (office internal network) ----
    public const string DefaultCrmHost = "192.168.1.220";
    public const int DefaultCrmPort = 800;

    // ---- Xray configuration tags (must match on both sides) ----
    public const string PortalVlessInboundTag = "public-in";
    public const string PortalTunnelInboundTag = "portal-tunnel";
    public const string ReverseOutTag = "reverse-out";      // portal side
    public const string ReverseInTag = "reverse-in";         // bridge side
    public const string ReverseDirectTag = "reverse-direct"; // bridge freedom outbound
    public const string DefaultBridgeClientEmail = "office-bridge";

    // ---- End-to-end test (executed on the VPS through SSH) ----
    public const string EndToEndUrl = "http://127.0.0.1:18080/";

    /// <summary>CRM redirect target that marks a successful end-to-end test.</summary>
    public const string EndToEndSuccessLocation = "/Cartables/Cartables/HomePage";

    // ---- Protected resources that must never be touched ----
    public const string ProtectedXuiConfig = "/usr/local/x-ui/bin/config.json";
    public const string ProtectedXuiService = "x-ui.service";

    /// <summary>Marker embedded in files fully owned by OfficeBridge Manager.</summary>
    public const string ManagedFileMarker = "OfficeBridge Manager";

    /// <summary>How long a tunnel E2E response may take (seconds).</summary>
    public const int EndToEndTimeoutSeconds = 15;

    /// <summary>How many deployment backups to retain.</summary>
    public const int MaxRetainedBackups = 20;
}
