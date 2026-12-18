namespace OfficeBridgeManager.Core.Models;

/// <summary>Overall status of a recorded operation report.</summary>
public enum ReportStatus
{
    Running,
    Success,
    Failed,
    Partial,
}

/// <summary>One step inside an operation report.</summary>
public sealed class ReportStep
{
    public required string Title { get; init; }

    public bool Success { get; init; }

    public int DurationMs { get; init; }

    public string? Error { get; init; }

    public string? Detail { get; init; }

    public DateTime? ExecutedAtUtc { get; init; }
}

/// <summary>A persisted, reviewable record of a deployment / diagnostic operation.</summary>
public sealed class OperationReport
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public required string Title { get; init; }

    public required DateTime StartedAtUtc { get; init; }

    public DateTime? FinishedAtUtc { get; set; }

    public ReportStatus Status { get; set; } = ReportStatus.Running;

    public List<ReportStep> Steps { get; init; } = new();

    public string? Error { get; set; }

    /// <summary>Machine context snapshot (OS, versions) for later inspection.</summary>
    public string? EnvironmentSummary { get; set; }
}

/// <summary>The end-to-end HTTP test outcome.</summary>
public sealed class EndToEndResult
{
    public required bool Success { get; init; }

    public required int? HttpCode { get; init; }

    /// <summary>Location header returned by the internal service (any 2xx/3xx answer means the chain works).</summary>
    public string? RedirectLocation { get; init; }

    public string? Detail { get; init; }

    /// <summary>When not successful: which part of the chain failed.</summary>
    public TunnelFailureComponent? FailureComponent { get; init; }
}
