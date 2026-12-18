namespace OfficeBridgeManager.Core.Models;

/// <summary>Services watched by the application (v0.2.0 adds the panel side).</summary>
public enum ManagedServiceKind
{
    /// <summary>xray-office-portal.service on the VPS.</summary>
    Portal,

    /// <summary>The local Xray bridge process + scheduled task.</summary>
    Bridge,

    /// <summary>The user's existing Sanaei / X-UI panel (restart only with confirmation).</summary>
    SanaeiPanel,

    /// <summary>The Caddy web server managed by the integration.</summary>
    Caddy,
}

public enum ServiceAction
{
    Start,
    Stop,
    Restart,
    Enable,
    Disable,
}

/// <summary>High-level state of a managed service.</summary>
public enum ServiceState
{
    Unknown,
    NotInstalled,
    Stopped,
    Running,
    Failed,
    Disabled,
    Partial,
}

/// <summary>Snapshot of a managed service at a point in time.</summary>
public sealed class ServiceSnapshot
{
    public required ManagedServiceKind Kind { get; init; }

    public required ServiceState State { get; init; }

    public bool Enabled { get; init; }

    public int? Pid { get; init; }

    public string? Description { get; init; }

    /// <summary>Last log lines (journalctl for portal, xray log for bridge).</summary>
    public string? RecentLog { get; init; }

    /// <summary>Extra state lines, e.g. "active (running) since …".</summary>
    public string? StatusText { get; init; }

    public DateTime CheckedAtUtc { get; init; } = DateTime.UtcNow;

    public static ServiceSnapshot Unknown(ManagedServiceKind kind) => new()
    {
        Kind = kind,
        State = ServiceState.Unknown,
        Enabled = false,
    };
}

/// <summary>Result of a service control action.</summary>
public sealed class ServiceControlResult
{
    public required ServiceAction Action { get; init; }

    public required ManagedServiceKind Kind { get; init; }

    public bool Success { get; init; }

    public string? Message { get; init; }

    public string? Detail { get; init; }
}
