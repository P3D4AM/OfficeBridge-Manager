using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Core.Abstractions;

// ---------------------------------------------------------------------------
// System / environment probing
// ---------------------------------------------------------------------------

public sealed record WindowsSystemInfo(
    string Caption,
    string Version,
    string Build,
    string Architecture,
    bool Is64Bit,
    bool IsElevated);

public interface ISystemProbe
{
    WindowsSystemInfo GetWindowsInfo();
}

/// <summary>Locate + inspect the local Xray binary shipped with v2rayN.</summary>
public sealed record XrayBinaryInfo(
    string Path,
    bool Exists,
    string? Version,
    string? Sha256,
    long SizeBytes);

// ---------------------------------------------------------------------------
// Xray configuration generation
// ---------------------------------------------------------------------------

public interface IXrayConfigService
{
    /// <summary>Full portal.json content for the VPS (VLESS Reverse, new layout).</summary>
    string GeneratePortalConfig(AppSettings settings, Guid profileUuid);

    /// <summary>Full office-bridge.json content for the Windows bridge.</summary>
    string GenerateBridgeConfig(AppSettings settings, Guid profileUuid);

    /// <summary>systemd unit of the dedicated portal service.</summary>
    string GeneratePortalSystemdUnit(AppSettings settings);

    /// <summary>Scheduled-task XML for the Windows bridge (boot, SYSTEM, restart-on-failure).</summary>
    string GenerateBridgeTaskXml(string xrayPath, string configPath, string workingDirectory);

    /// <summary>Heuristics proving a remote file belongs to OfficeBridge before touching it.</summary>
    bool LooksLikeManagedUnit(string unitContent);

    /// <summary>
    /// Multi-signal, settings-derived fingerprint of our own portal.json.
    /// Ambiguous, partial or foreign structures never match.
    /// </summary>
    bool LooksLikeManagedConfig(string configContent, VpsSettings vps);
}

public sealed record ValidationOutcome(bool IsValid, string Output, string Error)
{
    public static ValidationOutcome Ok(string output) => new(true, output, string.Empty);

    public static ValidationOutcome Fail(string output, string error) => new(false, output, error);
}

// ---------------------------------------------------------------------------
// Deployment (VPS portal side)
// ---------------------------------------------------------------------------

public sealed record PortAvailabilityReport(
    int PortalPort,
    bool PortalPortFree,
    int TunnelPort,
    bool TunnelPortFree,
    IReadOnlyList<string> OccupiedDetails);

public sealed record PortalInstallResult(bool Success, string? Error, string? Detail, bool RollbackPerformed, string? RollbackReport);

public sealed record RollbackOutcome(bool Success, string Report);

public interface IVpsDeploymentService
{
    /// <summary>Checks the portal/tunnel listeners on the VPS using ss.</summary>
    Task<PortAvailabilityReport> CheckPortAvailabilityAsync(CancellationToken ct);

    /// <summary>Validates the given config content remotely in a temporary file.</summary>
    Task<ValidationOutcome> ValidatePortalConfigOnVpsAsync(string portalConfigContent, CancellationToken ct);

    /// <summary>Installs config + unit + service. On failure restores the previous state.</summary>
    Task<PortalInstallResult> InstallPortalAsync(DeploymentContext ctx, CancellationToken ct);

    /// <summary>Restores a backup (or fully removes the deployment when no backup exists).</summary>
    Task<RollbackOutcome> RollbackPortalAsync(BackupEntry? backup, CancellationToken ct);

    Task<ServiceSnapshot> GetPortalStatusAsync(CancellationToken ct);

    Task<ServiceControlResult> ControlPortalAsync(ServiceAction action, CancellationToken ct);

    Task UninstallPortalAsync(CancellationToken ct);
}

// ---------------------------------------------------------------------------
// Deployment (Windows bridge side)
// ---------------------------------------------------------------------------

public sealed record BridgeInstallResult(bool Success, string? Error, string? Detail, bool RollbackPerformed, string? RollbackReport);

public interface IBridgeDeploymentService
{
    /// <summary>Locates v2rayN's xray.exe (configured path first, common paths fallback).</summary>
    Task<XrayBinaryInfo> LocateWindowsXrayAsync(CancellationToken ct);

    /// <summary>Copies xray.exe into ProgramData (never touches the v2rayN original).</summary>
    Task<XrayBinaryInfo> PrepareLocalXrayAsync(CancellationToken ct);

    /// <summary>Installs config + scheduled task and starts the bridge process.</summary>
    Task<BridgeInstallResult> InstallBridgeAsync(DeploymentContext ctx, CancellationToken ct);

    Task<ServiceSnapshot> GetBridgeStatusAsync(CancellationToken ct);

    Task<ServiceControlResult> ControlBridgeAsync(ServiceAction action, CancellationToken ct);

    Task<ValidationOutcome> ValidateLocalConfigAsync(string localConfigPath, CancellationToken ct);

    Task RollbackBridgeAsync(BackupEntry? backup, bool wasRunningBefore, CancellationToken ct);

    Task UninstallBridgeAsync(bool removeFiles, CancellationToken ct);
}

// ---------------------------------------------------------------------------
// Diagnostics
// ---------------------------------------------------------------------------

public interface IDiagnosticsService
{
    Task<IReadOnlyList<DiagnosticResult>> RunAllAsync(IProgress<StageProgress>? progress, CancellationToken ct);

    Task<DiagnosticResult> RunAsync(DiagnosticId id, CancellationToken ct);
}

public interface IEndToEndTester
{
    /// <summary>HTTP test against the portal loopback port (executed on the VPS via SSH).</summary>
    Task<EndToEndResult> TestViaPortalAsync(CancellationToken ct);
}

/// <summary>TLS certificate inspection outcome (executed on the VPS).</summary>
public sealed record CertificateReport(
    bool CertificateReadable,
    bool PrivateKeyReadable,
    DateTime? NotAfter,
    int DaysRemaining,
    bool ContainsHostSan,
    bool KeyMatchesCertificate,
    string? Subject,
    string? Issuer,
    string? Detail);

public interface ICertificateInspector
{
    Task<CertificateReport> InspectAsync(CancellationToken ct);
}

// ---------------------------------------------------------------------------
// Storage: settings, secrets, backups, reports
// ---------------------------------------------------------------------------

public interface ISettingsService
{
    AppSettings Current { get; }

    /// <summary>Persists the non-secret part of the settings atomically.</summary>
    Task SaveAsync(AppSettings settings, CancellationToken ct);

    Task ReloadAsync(CancellationToken ct);
}

/// <summary>Protected secret storage (DPAPI on Windows).</summary>
public interface ISecretStore
{
    Task SaveSecretAsync(string key, string? value, CancellationToken ct);

    /// <summary>Returns the stored secret or null.</summary>
    Task<string?> GetSecretAsync(string key, CancellationToken ct);

    Task DeleteSecretAsync(string key, CancellationToken ct);
}

public interface IPathProvider
{
    /// <summary>C:\ProgramData\OfficeBridge (or test override).</summary>
    string ProgramDataDir { get; }

    string BridgeConfigPath { get; }

    string BridgeXrayPath { get; }

    string BridgeTaskXmlPath { get; }

    string SettingsFilePath { get; }

    string SecretsFilePath { get; }

    string LogsDir { get; }

    string XrayAccessLogPath { get; }

    string XrayErrorLogPath { get; }

    string ReportsDir { get; }

    string BackupsDir { get; }

    string TempDir { get; }

    /// <summary>Creates every directory the application owns.</summary>
    void EnsureDirectories();
}

public interface IBackupService
{
    /// <summary>Captures current remote + local state; null when nothing exists yet.</summary>
    Task<BackupEntry?> CreateBackupAsync(string note, CancellationToken ct);

    Task<IReadOnlyList<BackupEntry>> ListBackupsAsync(CancellationToken ct = default);

    Task<BackupEntry?> GetBackupAsync(string id, CancellationToken ct = default);

    /// <summary>Restores both sides from a backup (portal through safe re-deploy, bridge locally).</summary>
    Task<RollbackOutcome> RestoreBackupAsync(string backupId, CancellationToken ct);

    Task DeleteBackupAsync(string id, CancellationToken ct);
}

public enum ReportExportFormat
{
    Txt,
    Json,
}

public interface IReportService
{
    /// <summary>Persists a finished report.</summary>
    void Record(OperationReport report);

    IReadOnlyList<OperationReport> LoadReports(int limit = 100);

    Task<string> ExportReportAsync(string reportId, ReportExportFormat format, string destinationPath, CancellationToken ct);
}

/// <summary>User-facing interactions required during deployment (host key, final summary, service restart).</summary>
public interface IDeploymentInteraction
{
    Task<HostKeyDecision> ConfirmHostKeyAsync(HostKeyFingerprintInfo fingerprint, CancellationToken ct);

    Task<bool> ConfirmDeploymentAsync(DeploymentSummary summary, CancellationToken ct);

    /// <summary>
    /// v0.2.0: explicit confirmation before restarting a live shared service
    /// (e.g. x-ui) — user connections drop for a short moment.
    /// </summary>
    Task<bool> ConfirmServiceRestartAsync(string serviceName, string impact, CancellationToken ct);

    /// <summary>
    /// v0.2.0: asks the user to pick the Sanaei inbound their current users
    /// connect to (shown after detection). Returns the chosen tag, or null
    /// to abort the deployment.
    /// </summary>
    Task<string?> SelectInboundAsync(IReadOnlyList<SanaeiInboundInfo> inbounds, string? currentTag, CancellationToken ct);
}

// ---------------------------------------------------------------------------
// Sanaei / X-UI integration (v0.2.0)
// ---------------------------------------------------------------------------

public interface ISanaeiService
{
    /// <summary>Read-only detection of panel version, DB structure, inbounds and template.</summary>
    Task<SanaeiPanelSnapshot> DetectAsync(CancellationToken ct);

    /// <summary>Pure merge plan for the current snapshot + settings (no writes).</summary>
    Task<SanaeiMergePlan> BuildMergePlanAsync(SanaeiPanelSnapshot snapshot, CancellationToken ct);

    /// <summary>Validates the candidate full config with the panel's xray binary (run -test).</summary>
    Task<ValidationOutcome> ValidateCandidateAsync(SanaeiPanelSnapshot snapshot, SanaeiMergePlan plan, CancellationToken ct);

    /// <summary>
    /// Applies the plan: SQLite backup → transactional UPDATE of ONLY
    /// xrayTemplateConfig → user-confirmed x-ui restart → verification.
    /// </summary>
    Task<SanaeiApplyResult> ApplyAsync(SanaeiPanelSnapshot snapshot, SanaeiMergePlan plan, bool restartConfirmed, CancellationToken ct);

    /// <summary>Restores the template value from the given remote backup DB file.</summary>
    Task<SanaeiApplyResult> RollbackAsync(string backupRemotePath, CancellationToken ct);

    Task<ServiceSnapshot> GetPanelServiceStatusAsync(CancellationToken ct);
}

// ---------------------------------------------------------------------------
// Caddy + domain/TLS management (v0.2.0)
// ---------------------------------------------------------------------------

public sealed record CaddySnapshot(
    bool Installed,
    string? Version,
    string CaddyfilePath,
    bool FileExists,
    string? CurrentContent,
    bool OurBlocksPresent,
    string ServiceState,
    string? Detail);

public sealed record CaddyApplyResult(
    bool Success,
    string? Error,
    string? Detail,
    bool RollbackPerformed,
    string? RollbackReport);

public sealed record CaddyCertificateReport(
    bool ListenerReachable,
    DateTime? NotAfter,
    int DaysRemaining,
    bool Port80Listening,
    string? Detail);

public interface ICaddyService
{
    Task<CaddySnapshot> DetectAsync(CancellationToken ct);

    /// <summary>Builds the candidate Caddyfile (pure merge; no writes).</summary>
    Task<(string Content, bool Changed, IReadOnlyList<string> Changes)> BuildPlanAsync(CancellationToken ct);

    Task<ValidationOutcome> ValidateCandidateAsync(string candidateContent, CancellationToken ct);

    /// <summary>Backup → staged write → validate → atomic swap → reload → verify → rollback on failure.</summary>
    Task<CaddyApplyResult> ApplyAsync(CancellationToken ct);

    Task<CaddyApplyResult> RollbackAsync(CancellationToken ct);

    Task<ServiceSnapshot> GetCaddyServiceStatusAsync(CancellationToken ct);

    /// <summary>TLS certificate served by the internal loopback listener (8443).</summary>
    Task<CaddyCertificateReport> InspectInternalCertificateAsync(CancellationToken ct);
}

/// <summary>Resolves host names (A/AAAA) — injectable for tests.</summary>
public interface IDnsResolver
{
    Task<IReadOnlyList<System.Net.IPAddress>> ResolveAsync(string host, CancellationToken ct);
}

/// <summary>Outcome of the domain/DNS verification step.</summary>
public sealed record DomainCheckReport(
    bool Resolves,
    IReadOnlyList<System.Net.IPAddress> Addresses,
    bool PointsAtVps,
    string Detail);

/// <summary>Checks that the user's domain points at the user's VPS.</summary>
public interface IDomainCheckService
{
    Task<DomainCheckReport> CheckAsync(CancellationToken ct);
}

// ---------------------------------------------------------------------------
// Firewall management (v0.2.0)
// ---------------------------------------------------------------------------

public interface IFirewallService
{
    Task<FirewallBackendStatus> DetectBackendsAsync(CancellationToken ct);

    Task<FirewallRuleState> GetRuleStateAsync(CancellationToken ct);

    /// <summary>Blocks public TCP/443 on IPv4+IPv6 (idempotent, persisted, verified). dryRun only previews.</summary>
    Task<FirewallApplyResult> ApplyBlock443Async(bool dryRun, CancellationToken ct);

    /// <summary>Removes exactly our rules and re-persists; other rules untouched.</summary>
    Task<FirewallApplyResult> RollbackAsync(CancellationToken ct);
}

/// <summary>Windows scheduled task that runs the bridge at boot as SYSTEM.</summary>
public interface ITaskSchedulerService
{
    Task<bool> IsTaskRegisteredAsync(CancellationToken ct);

    /// <summary>Registers (or replaces) the OfficeBridge task from the given task XML.</summary>
    Task<bool> EnsureBridgeTaskAsync(string taskXml, CancellationToken ct);

    Task<bool> DeleteTaskAsync(CancellationToken ct);

    Task<bool> ChangeTaskStateAsync(bool enabled, CancellationToken ct);

    /// <summary>Readable state (last run time/result) of the task.</summary>
    Task<string> GetTaskInfoAsync(CancellationToken ct);
}

/// <summary>TCP reachability probe (injectable for tests).</summary>
public interface ITcpProbe
{
    Task<bool> CanConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct);
}
