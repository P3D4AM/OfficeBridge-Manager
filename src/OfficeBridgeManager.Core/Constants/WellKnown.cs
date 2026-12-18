namespace OfficeBridgeManager.Core.Constants;

/// <summary>
/// Fixed, well-known values of the OfficeBridge deployment topology.
/// PRODUCT RULE (v0.2.0): this file must never carry the personal
/// infrastructure of any individual (no real IPs, domains, UUIDs, certificate
/// paths or private port choices). Everything user-specific is collected in
/// the first-run wizard. Documentation/test samples use RFC 5737 / RFC 2606
/// addresses (203.0.113.0/24, 192.168.10.0/24, office.example.com).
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
    // NO default host / certificate paths: these are the user's own values and
    // are collected during the first-run wizard (privacy requirement).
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

    // ---- Ports (generic product constants, not personal infrastructure) ----
    /// <summary>Public VLESS+TLS inbound port of the dedicated portal.</summary>
    public const int DefaultPortalPort = 443;

    /// <summary>Local (loopback) tunnel port on the VPS.</summary>
    public const int DefaultLocalTunnelPort = 18080;

    /// <summary>Loopback HTTPS port of the internal Caddy listener.</summary>
    public const int CaddyInternalHttpsPort = 8443;

    // ---- Xray configuration tags (must match on both sides) ----
    public const string PortalVlessInboundTag = "public-in";
    public const string PortalTunnelInboundTag = "portal-tunnel";
    public const string ReverseOutTag = "reverse-out";      // portal side
    public const string ReverseInTag = "reverse-in";         // bridge side
    public const string ReverseDirectTag = "reverse-direct"; // bridge freedom outbound
    public const string DefaultBridgeClientEmail = "office-bridge";

    // ---- End-to-end test (executed on the VPS through SSH) ----
    /// <summary>How long a tunnel E2E response may take (seconds).</summary>
    public const int EndToEndTimeoutSeconds = 15;

    // ---- Sanaei / X-UI integration ----
    /// <summary>Panel version this integration is developed and tested against.</summary>
    public const string SanaeiSupportedPanelVersion = "3.12.0";

    /// <summary>SQLite database of the panel (read for detection, updated only transactionally).</summary>
    public const string SanaeiDbPath = "/etc/x-ui/x-ui.db";

    /// <summary>Settings-table key holding the xray template (routing/outbounds section).</summary>
    public const string SanaeiXrayTemplateKey = "xrayTemplateConfig";

    /// <summary>Generated config of the panel — READ-ONLY, never written by OfficeBridge.</summary>
    public const string SanaeiGeneratedConfigPath = "/usr/local/x-ui/bin/config.json";

    /// <summary>Outbound tag OfficeBridge adds to the Sanaei xray template.</summary>
    public const string SanaeiOutboundTag = "office-crm";

    /// <summary>The panel's systemd service (restart ONLY with user confirmation).</summary>
    public const string SanaeiServiceName = "x-ui";

    /// <summary>Remote directory holding OfficeBridge backups (Sanaei DB, Caddyfile, firewall rules).</summary>
    public const string RemoteBackupDir = "/var/backups/officebridge";

    /// <summary>netfilter comment marking firewall rules owned by OfficeBridge.</summary>
    public const string FirewallRuleComment = "officebridge-manager-block-443";

    /// <summary>The only port blocked from the internet (ACME port 80 stays open).</summary>
    public const int FirewallBlockedPort = 443;

    // ---- Caddy ----
    /// <summary>Default Caddyfile location (verified, not assumed, during deployment).</summary>
    public const string CaddyDefaultCaddyfilePath = "/etc/caddy/Caddyfile";

    /// <summary>Caddy systemd service (reloaded only after successful validation).</summary>
    public const string CaddyServiceName = "caddy";

    public const string CaddyManagedBlockBegin = "# BEGIN OfficeBridge Manager (managed) — do not edit";
    public const string CaddyManagedBlockEnd = "# END OfficeBridge Manager (managed)";

    // ---- V2RayN client-side rule export ----
    /// <summary>Outbound tag of the exported V2RayN routing rule (proxy = active tunnel).</summary>
    public const string V2RayNExportOutboundTag = "proxy";

    // ---- Protected resources that must never be touched ----
    public const string ProtectedXuiConfig = "/usr/local/x-ui/bin/config.json";
    public const string ProtectedXuiService = "x-ui.service";
    public const string ProtectedSanaeiDb = "/etc/x-ui/x-ui.db";

    /// <summary>Marker embedded in files fully owned by OfficeBridge Manager.</summary>
    public const string ManagedFileMarker = "OfficeBridge Manager";

    /// <summary>How many deployment backups to retain.</summary>
    public const int MaxRetainedBackups = 20;
}
