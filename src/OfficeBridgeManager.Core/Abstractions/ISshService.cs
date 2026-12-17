using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Core.Abstractions;

/// <summary>Result of a remote command execution.</summary>
public sealed record RemoteCommandResult(int ExitCode, string Output, string Error)
{
    public bool IsSuccess => ExitCode == 0;
}

/// <summary>Fingerprint material of an SSH host key.</summary>
public sealed record HostKeyFingerprintInfo(
    string KeyAlgorithm,
    int KeyLengthBits,
    string Sha256Base64,
    string Sha256Hex,
    string Md5Hex);

/// <summary>User decision when an unknown host key is presented.</summary>
public enum HostKeyDecision
{
    AcceptAndStore,
    Reject,
}

/// <summary>Raised when the user explicitly rejects an unknown host key.</summary>
public sealed class HostKeyRejectedException(string message) : Exception(message);

/// <summary>Raised when the host key differs from the stored, accepted fingerprint.</summary>
public sealed class HostKeyChangedException(string message) : Exception(message);

/// <summary>Handler invoked when the host key is unknown — the UI must ask the user.</summary>
public delegate Task<HostKeyDecision> HostKeyConfirmationHandler(
    HostKeyFingerprintInfo fingerprint,
    CancellationToken cancellationToken);

/// <summary>Everything needed to establish the SSH connection.</summary>
public sealed record SshConnectOptions(
    string Host,
    int Port,
    string Username,
    SshAuthMode AuthMode,
    string? Password,
    string? PrivateKeyPath,
    string? PrivateKeyPassphrase,
    string? ExpectedHostFingerprintSha256);

/// <summary>
/// SSH + SFTP transport towards the VPS.
/// Implementations MUST verify the host key strictly (no auto-accept).
/// </summary>
public interface ISshService : IDisposable
{
    bool IsConnected { get; }

    string? ConnectedHost { get; }

    /// <summary>Raised when the presented host key is unknown and needs explicit approval.</summary>
    event HostKeyConfirmationHandler? HostKeyConfirmationRequired;

    /// <summary>True when the user approved a brand-new fingerprint during the last connect.</summary>
    bool HostKeyWasConfirmedThisSession { get; }

    Task ConnectAsync(SshConnectOptions options, CancellationToken ct);

    void Disconnect();

    Task<RemoteCommandResult> RunCommandAsync(string command, CancellationToken ct);

    Task<bool> FileExistsAsync(string remotePath, CancellationToken ct);

    /// <summary>Returns the file content or null when it does not exist.</summary>
    Task<string?> ReadTextFileAsync(string remotePath, CancellationToken ct);

    Task WriteTextFileAsync(string remotePath, string content, CancellationToken ct);

    Task DownloadFileAsync(string remotePath, string localDestinationPath, CancellationToken ct);
}
