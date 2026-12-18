namespace OfficeBridgeManager.Core.Models;

/// <summary>Identifier of every wizard / deployment stage (order matters).</summary>
public enum DeploymentStageId
{
    WindowsOsDetect = 1,
    XrayPathDetect = 2,
    LocalXrayVersion = 3,
    VpsDetailsValidation = 4,
    SshConnect = 5,
    HostKeyConfirmation = 6,
    VpsOsPrerequisites = 7,
    VpsPortAvailability = 8,
    TlsCertificateInspection = 9,
    WindowsInternalServiceConnectivity = 10,
    UuidGeneration = 11,
    ConfigGeneration = 12,
    DeploymentSummary = 13,
    ConfigValidation = 14,
    BackupPreparation = 15,
    PortalInstallation = 16,
    BridgeInstallation = 17,
    EndToEndTest = 18,
}

/// <summary>Execution status of a single stage.</summary>
public enum StageStatus
{
    NotRun,
    Running,
    Success,
    Failed,
    Skipped,
    Warning,
    AwaitingUser,
}

/// <summary>Live progress notification emitted while a stage runs.</summary>
public sealed record StageProgress(
    DeploymentStageId Stage,
    string Title,
    StagePhase Phase,
    string? Message = null);

public enum StagePhase
{
    Started,
    Info,
    Completed,
    Failed,
    UserInput,
}

/// <summary>Outcome of one executed stage.</summary>
public sealed class StageOutcome
{
    public DeploymentStageId Stage { get; init; } = default;

    public StageStatus Status { get; init; } = StageStatus.NotRun;

    public string Title { get; init; } = string.Empty;

    public string? Message { get; init; }

    public string? Detail { get; init; }

    public int DurationMs { get; init; }

    /// <summary>Whether executing a rollback for this stage is meaningful.</summary>
    public bool SupportsRollback { get; init; }
}

/// <summary>Everything carried through one deployment run.</summary>
public sealed class DeploymentContext
{
    public required AppSettings Settings { get; init; }

    /// <summary>The profile UUID generated (or reused) during the run.</summary>
    public Guid ProfileUuid { get; set; }

    /// <summary>Generated portal.json content (VPS side).</summary>
    public string? PortalConfigJson { get; set; }

    /// <summary>Generated office-bridge.json content (Windows side).</summary>
    public string? BridgeConfigJson { get; set; }

    /// <summary>Generated systemd unit content.</summary>
    public string? PortalUnitContent { get; set; }

    /// <summary>Generated scheduled-task XML.</summary>
    public string? BridgeTaskXml { get; set; }

    /// <summary>Backup created before changing anything (null on fresh install).</summary>
    public BackupEntry? PreDeploymentBackup { get; set; }

    /// <summary>
    /// Restore mode: the operator explicitly asked to rebuild OUR OWN paths,
    /// so unmanaged leftovers at those paths may be replaced.
    /// </summary>
    public bool RestoreMode { get; set; }

    /// <summary>Collects stage outcomes in execution order.</summary>
    public List<StageOutcome> Outcomes { get; } = new();

    public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>Final result of a deployment run.</summary>
public sealed class DeploymentResult
{
    public bool Success { get; init; }

    public DeploymentStageId? FailedStage { get; init; }

    public string? Error { get; init; }

    public string? ErrorDetail { get; init; }

    /// <summary>Whether a rollback was performed after a failure.</summary>
    public bool RollbackPerformed { get; init; }

    public string? RollbackReport { get; init; }

    public IReadOnlyList<StageOutcome> Stages { get; init; } = Array.Empty<StageOutcome>();

    public TimeSpan Duration { get; init; }
}

/// <summary>Information shown to the user before the write phases begin.</summary>
public sealed class DeploymentSummary
{
    public required AppSettings Settings { get; init; }

    public required Guid ProfileUuid { get; init; }

    public required string PortalConfigJson { get; init; }

    public required string BridgeConfigJson { get; init; }

    public required string PortalUnit { get; init; }
}
