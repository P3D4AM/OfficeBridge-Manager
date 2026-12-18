using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Core.Logic;

public enum FileAccessIntent
{
    Read,
    Write,
}

/// <summary>
/// Hard allow-list of remote paths OfficeBridge may touch. Everything else —
/// x-ui config, DFR, strongSwan, IPsec, the running tunnel — is untouchable.
/// </summary>
public static class PathPolicy
{
    private static readonly string[] ProtectedKeywords =
    {
        "x-ui", "strongswan", "ipsec", "dfr", "wireguard", "wg-quick", "openvpn",
    };

    /// <summary>Validates a remote path against the access policy.</summary>
    public static PathPolicyResult CheckAccess(string remotePath, FileAccessIntent intent, VpsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrWhiteSpace(remotePath) || !remotePath.StartsWith("/", StringComparison.Ordinal))
        {
            return PathPolicyResult.Deny("مسیر باید مطلق (شروع‌شونده با /) باشد.");
        }

        if (remotePath.Contains("..", StringComparison.Ordinal) || remotePath.Contains('\n') || remotePath.Contains('\r'))
        {
            return PathPolicyResult.Deny("مسیر شامل توالی غیرمجاز (.. یا خط جدید) است.");
        }

        // Explicit protection of foreign software against WRITES — reading
        // the x-ui Xray binary (read-only usage) stays allowed below.
        if (intent == FileAccessIntent.Write)
        {
            foreach (var keyword in ProtectedKeywords)
            {
                if (remotePath.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                {
                    return PathPolicyResult.Deny(
                        $"مسیر «{remotePath}» به منابع محافظت‌شده غیر OfficeBridge اشاره می‌کند و هرگز قابل تغییر نیست.");
                }
            }
        }

        var allowed = intent == FileAccessIntent.Read
            ? IsReadablePath(remotePath, settings)
            : IsWritablePath(remotePath, settings);

        return allowed
            ? PathPolicyResult.Allow()
            : PathPolicyResult.Deny($"مسیر «{remotePath}» خارج از محدوده مجاز {intent} OfficeBridge است.");
    }

    private static bool IsReadablePath(string path, VpsSettings settings)
    {
        // Everything writable is naturally readable, plus read-only material.
        return IsWritablePath(path, settings)
            || path == settings.XrayBinaryPath
            || path == settings.TlsCertificatePath
            || path == settings.TlsPrivateKeyPath
            || path == settings.CaddyfilePath
            || path == WellKnown.SanaeiDbPath
            || path == WellKnown.SanaeiGeneratedConfigPath
            || path == "/etc/os-release"
            || path == "/etc/debian_version"
            || path == WellKnown.ProtectedXuiConfig;
    }

    private static bool IsWritablePath(string path, VpsSettings settings)
    {
        // Our own config file + staged variants (validation/backup suffixes).
        if (IsUnderDir(path, WellKnown.RemoteConfigDir))
        {
            return true;
        }

        if (path == WellKnown.RemotePortalUnitPath
            || path.StartsWith(WellKnown.RemotePortalUnitPath + ".", StringComparison.Ordinal))
        {
            return true;
        }

        // Own log directory (created / appended by our service).
        if (IsUnderDir(path, WellKnown.RemoteLogDir))
        {
            return true;
        }

        // v0.2.0: remote backup directory (Sanaei DB backups, apply scripts,
        // Caddyfile backups, firewall rule dumps) — all OfficeBridge-owned.
        if (IsUnderDir(path, WellKnown.RemoteBackupDir))
        {
            return true;
        }

        // The Caddyfile itself + its staged variants (".obm-new" / ".obm-restore").
        var caddyfile = settings.CaddyfilePath;
        if (string.Equals(path, caddyfile, StringComparison.Ordinal)
            || path.StartsWith(caddyfile + ".obm-", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static bool IsUnderDir(string path, string directory)
    {
        return path.Equals(directory, StringComparison.Ordinal)
            || path.StartsWith(directory.TrimEnd('/') + "/", StringComparison.Ordinal);
    }
}

public sealed record PathPolicyResult(bool Allowed, string? Reason)
{
    public static PathPolicyResult Allow() => new(true, null);

    public static PathPolicyResult Deny(string reason) => new(false, reason);
}
