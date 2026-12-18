namespace OfficeBridgeManager.Core.Models;

/// <summary>All diagnostic checks available in the troubleshooting page.</summary>
public enum DiagnosticId
{
    SshConnection,
    HostKeyValidation,
    VpsOperatingSystem,
    VpsXrayVersion,
    WindowsXrayVersion,
    CertificateReadability,
    CertificateExpiration,
    CertificateSanIpValidation,
    CertificateKeyMatching,
    TcpPortAvailability,
    WindowsToInternalServiceConnection,
    WindowsToPortalConnection,
    PortalServiceStatus,
    BridgeTaskStatus,
    XrayConfigurationValidation,
    ReverseTunnelConnectivity,
    EndToEndHttpTest,
}

/// <summary>Status of a diagnostic check.</summary>
public enum CheckStatus
{
    NotRun,
    Running,
    Passed,
    Warning,
    Failed,
    Skipped,
}

/// <summary>
/// When the reverse tunnel fails, the component the failure belongs to —
/// used to present a precise cause and a concrete fix to the user.
/// </summary>
public enum TunnelFailureComponent
{
    Tcp,
    Tls,
    Uuid,
    ReverseHandshake,
    Routing,
    Firewall,
    InternalServiceConnectivity,
    Unknown,
}

/// <summary>Result of a single diagnostic check.</summary>
public sealed class DiagnosticResult
{
    public required DiagnosticId Id { get; init; }

    public required string Title { get; init; }

    public required CheckStatus Status { get; set; }

    /// <summary>Technical detail of what was observed.</summary>
    public string? Detail { get; set; }

    /// <summary>Suggested fix (Persian, user-facing).</summary>
    public string? Hint { get; set; }

    /// <summary>Populated only when the reverse-tunnel chain fails.</summary>
    public TunnelFailureComponent? TunnelComponent { get; set; }

    public int DurationMs { get; set; }

    public DateTime ExecutedAtUtc { get; init; } = DateTime.UtcNow;
}
