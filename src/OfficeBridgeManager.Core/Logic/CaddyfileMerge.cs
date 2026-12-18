using OfficeBridgeManager.Core.Constants;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>
/// Pure merge of the OfficeBridge managed site blocks into an existing
/// Caddyfile. The two logical listeners are wrapped in BEGIN/END markers so
/// that every other site of the user is preserved byte-for-byte and the merge
/// is idempotent. Values come from the user's own settings — nothing is
/// hard-coded to any private infrastructure.
/// </summary>
public static class CaddyfileMerge
{
    /// <summary>The managed block content for the current settings.</summary>
    public static string BuildManagedBlocks(string domain, int internalHttpsPort, int portalTunnelPort)
    {
        if (string.IsNullOrWhiteSpace(domain))
        {
            throw new ArgumentException("دامنه برای ساخت Caddyfile لازم است.", nameof(domain));
        }

        // Plain concatenation: raw-string interpolation stumbles over the
        // literal site-block braces.
        return string.Join("\n",
            WellKnown.CaddyManagedBlockBegin,
            domain + " {",
            "\treverse_proxy 127.0.0.1:" + portalTunnelPort,
            "}",
            string.Empty,
            "https://" + domain + ":" + internalHttpsPort + " {",
            "\tbind 127.0.0.1",
            "\treverse_proxy 127.0.0.1:" + portalTunnelPort,
            "}",
            WellKnown.CaddyManagedBlockEnd);
    }

    /// <summary>
    /// Merges the managed blocks into the current Caddyfile content.
    /// Returns the new content, whether anything changed and a Persian change
    /// description. Everything outside the markers is untouched.
    /// </summary>
    public static (string Content, bool Changed, IReadOnlyList<string> Changes) Merge(
        string currentCaddyfile,
        string domain,
        int internalHttpsPort,
        int portalTunnelPort)
    {
        var managed = BuildManagedBlocks(domain, internalHttpsPort, portalTunnelPort);
        var changes = new List<string>();

        var beginIndex = currentCaddyfile.IndexOf(WellKnown.CaddyManagedBlockBegin, StringComparison.Ordinal);
        if (beginIndex < 0)
        {
            var prefix = currentCaddyfile.Length == 0 ? string.Empty : currentCaddyfile.TrimEnd() + "\n\n";
            var merged = prefix + managed + "\n";
            changes.Add($"افزودن دو Listener مدیریت‌شده (عمومی {domain} و داخلی https://{domain}:{internalHttpsPort} روی 127.0.0.1) در انتهای Caddyfile.");
            return (merged, true, changes);
        }

        var endIndex = currentCaddyfile.IndexOf(WellKnown.CaddyManagedBlockEnd, beginIndex, StringComparison.Ordinal);
        if (endIndex < 0)
        {
            // BEGIN without END — the file is in an unknown state; refuse to touch it.
            changes.Add("ساختار Caddyfile مبهم است (نشانه BEGIN بدون END)؛ عملیات متوقف شد.");
            return (currentCaddyfile, false, changes);
        }

        var endLength = WellKnown.CaddyManagedBlockEnd.Length;
        var currentBlock = currentCaddyfile[beginIndex..(endIndex + endLength)];
        if (string.Equals(currentBlock, managed, StringComparison.Ordinal))
        {
            changes.Add("بلوک مدیریت‌شده OfficeBridge از قبل دقیقاً همین تنظیمات را دارد (اجرای مجدد بدون تغییر).");
            return (currentCaddyfile, false, changes);
        }

        var updated = currentCaddyfile[..beginIndex] + managed + currentCaddyfile[(endIndex + endLength)..];
        changes.Add($"به‌روزرسانی بلوک مدیریت‌شده (عمومی {domain}، داخلی https://{domain}:{internalHttpsPort} با bind 127.0.0.1، reverse_proxy به 127.0.0.1:{portalTunnelPort}).");
        return (updated, true, changes);
    }

    /// <summary>True when the current content carries our managed markers.</summary>
    public static bool HasManagedBlocks(string currentCaddyfile)
        => currentCaddyfile.Contains(WellKnown.CaddyManagedBlockBegin, StringComparison.Ordinal)
           && currentCaddyfile.Contains(WellKnown.CaddyManagedBlockEnd, StringComparison.Ordinal);
}
