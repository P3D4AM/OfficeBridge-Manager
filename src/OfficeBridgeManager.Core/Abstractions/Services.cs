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

    bool LooksLikeManagedConfig(string configContent);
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
    /// <summary>Checks 2443/18080 listeners on the VPS using ss.</summary>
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

/// <summary>User-facing interactions required during deployment (host key, final summary).</summary>
public interface IDeploymentInteraction
{
    Task<HostKeyDecision> ConfirmHostKeyAsync(HostKeyFingerprintInfo fingerprint, CancellationToken ct);

    Task<bool> ConfirmDeploymentAsync(DeploymentSummary summary, CancellationToken ct);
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
