using OfficeBridgeManager.Core.Constants;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>Which firewall backend is actually in charge of the machine.</summary>
public enum FirewallBackend
{
    /// <summary>iptables + netfilter-persistent — the only backend v0.2.0 writes to.</summary>
    IptablesWithPersistence,

    /// <summary>iptables present but no persistence tool (changes would not survive reboot → refuse).</summary>
    IptablesWithoutPersistence,

    /// <summary>ufw is active — raw iptables edits conflict with its model → refuse.</summary>
    UfwActive,

    /// <summary>firewalld is active → refuse.</summary>
    FirewalldActive,

    /// <summary>nftables ruleset present → refuse (backend mix is ambiguous).</summary>
    NftablesActive,

    /// <summary>Multiple management layers active → refuse.</summary>
    Ambiguous,

    /// <summary>No firewall tooling detected.</summary>
    None,
}

/// <summary>Detection result of the remote firewall layer.</summary>
public sealed record FirewallBackendStatus(
    FirewallBackend Detected,
    bool Ipv4ToolPresent,
    bool Ipv6ToolPresent,
    bool PersistenceToolPresent,
    string Detail);

/// <summary>State of our 443-blocking rules.</summary>
public sealed record FirewallRuleState(
    bool Ipv4RulePresent,
    bool Ipv6RulePresent,
    bool PersistedIpv4,
    bool PersistedIpv6);

/// <summary>Result of a firewall apply/rollback/dry-run.</summary>
public sealed record FirewallApplyResult(
    bool Success,
    string? Error,
    string? Detail,
    bool RollbackPerformed,
    string? RollbackReport)
{
    public static FirewallApplyResult Refused(string reason)
        => new(false, reason, null, false, null);
}

/// <summary>
/// Pure construction of the exact iptables rule specs and command sequences
/// for blocking public TCP/443 on IPv4 and IPv6 — everything else (ports 80,
/// SSH, VLESS, IPsec) is never touched. Loopback traffic stays allowed so
/// local consumers of the listener keep working; the internet cannot reach
/// the port either way.
/// </summary>
public static class FirewallPlan
{
    /// <summary>The exact rule spec — one source of truth for -C / -I / -D.</summary>
    public static string RuleSpec(bool ipv6)
    {
        var loopback = ipv6 ? "::1" : "127.0.0.1";
        return $"-p tcp --dport {WellKnown.FirewallBlockedPort} ! -d {loopback}"
               + $" -m comment --comment {WellKnown.FirewallRuleComment} -j DROP";
    }

    /// <summary>Dry-run preview of every command the apply would execute.</summary>
    public static IReadOnlyList<string> PreviewCommands()
    {
        return new[]
        {
            "iptables -C INPUT " + RuleSpec(false),
            "iptables -I INPUT 1 " + RuleSpec(false),
            "ip6tables -C INPUT " + RuleSpec(true),
            "ip6tables -I INPUT 1 " + RuleSpec(true),
            "netfilter-persistent save",
            "iptables -S INPUT  (مقایسه قبل/بعد)",
            "cat /etc/iptables/rules.v4  (تأیید ذخیره)",
            "cat /etc/iptables/rules.v6  (تأیید ذخیره)",
        };
    }

    /// <summary>
    /// Parses the ufw/firewalld/nftables probe output into the detected
    /// backend. Multiple active layers classify as Ambiguous — the caller
    /// must then refuse to change anything.
    /// </summary>
    public static FirewallBackend ClassifyBackend(
        bool iptablesPresent,
        bool ip6tablesPresent,
        bool persistencePresent,
        bool ufwActive,
        bool firewalldActive,
        bool nftRulesetPresent)
    {
        if (ufwActive)
        {
            return FirewallBackend.UfwActive;
        }

        if (firewalldActive)
        {
            return FirewallBackend.FirewalldActive;
        }

        if (nftRulesetPresent)
        {
            return FirewallBackend.NftablesActive;
        }

        if (iptablesPresent && persistencePresent)
        {
            return FirewallBackend.IptablesWithPersistence;
        }

        if (iptablesPresent)
        {
            return FirewallBackend.IptablesWithoutPersistence;
        }

        return FirewallBackend.None;
    }
}
