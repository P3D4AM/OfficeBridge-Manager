namespace OfficeBridgeManager.Core.Models;

/// <summary>
/// The 20 stages of the Sanaei-integration deployment (v0.2.0) — mirrors the
/// operational wizard structure. Unsupported components STOP the pipeline
/// loudly; nothing is ever skipped silently.
/// </summary>
public enum IntegrationStageId
{
    WindowsOsDetect = 1,
    XrayPathDetect = 2,
    VpsDetailsValidation = 3,
    SshConnect = 4,
    VpsOsPrerequisites = 5,
    SanaeiDetection = 6,
    SanaeiInboundReview = 7,
    SanaeiInboundSelection = 8,
    PortalPortAvailability = 9,
    TlsCertificateInspection = 10,
    WindowsInternalServiceConnectivity = 11,
    DomainDnsCheck = 12,
    DnsPointingCheck = 13,
    XuiMergePreview = 14,
    CaddyFirewallPreview = 15,
    DiffSummaryConfirmation = 16,
    UserApproval = 17,
    BackupAndApplyChanges = 18,
    BridgeInstallation = 19,
    EndToEndTest = 20,
}

/// <summary>Execution status of a single integration stage (mirrors StageStatus).</summary>
public enum IntegrationStageStatus
{
    NotRun,
    Running,
    Success,
    Failed,
    Warning,
    AwaitingUser,
}

/// <summary>Live progress notification of an integration stage.</summary>
public sealed record IntegrationProgress(
    IntegrationStageId Stage,
    string Title,
    StagePhase Phase,
    string? Message = null);

/// <summary>Outcome of one executed integration stage.</summary>
public sealed class IntegrationStageOutcome
{
    public required IntegrationStageId Stage { get; init; }

    public required string Title { get; init; }

    public required IntegrationStageStatus Status { get; init; }

    public string? Message { get; init; }

    public string? Detail { get; init; }

    public int DurationMs { get; init; }
}

/// <summary>Final result of an integration-mode deployment run.</summary>
public sealed class IntegrationDeploymentResult
{
    public bool Success { get; init; }

    public IntegrationStageId? FailedStage { get; init; }

    public string? Error { get; init; }

    public string? ErrorDetail { get; init; }

    public bool RollbackPerformed { get; init; }

    public string? RollbackReport { get; init; }

    public IReadOnlyList<IntegrationStageOutcome> Stages { get; init; } = Array.Empty<IntegrationStageOutcome>();

    public TimeSpan Duration { get; init; }
}
