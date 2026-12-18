using System.Net;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Infrastructure.Remote;
using OfficeBridgeManager.Infrastructure.Storage;
using Xunit;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// The firewall manager over the fake transport: only TCP/443 is blocked on
/// IPv4 and IPv6, existing rules are never touched, persistence is verified,
/// refusals (ufw/ambiguous) and rollback behave as specified.
/// </summary>
public sealed class FirewallPlanTests
{
    [Fact]
    public void RuleSpec_CarriesIdentifyingComment_BothFamilies()
    {
        var v4 = FirewallPlan.RuleSpec(ipv6: false);
        var v6 = FirewallPlan.RuleSpec(ipv6: true);

        Assert.Contains($"--dport {WellKnown.FirewallBlockedPort}", v4);
        Assert.Contains(WellKnown.FirewallRuleComment, v4);
        Assert.Contains("! -d 127.0.0.1", v4);
        Assert.Contains("! -d ::1", v6);
        Assert.Contains("DROP", v4);
    }

    [Fact]
    public void PreviewCommands_NeverFlushOrChangePolicies()
    {
        foreach (var command in FirewallPlan.PreviewCommands())
        {
            Assert.DoesNotContain(" -F", command, StringComparison.Ordinal);
            Assert.DoesNotContain("iptables -F", command, StringComparison.Ordinal);
            Assert.DoesNotContain(" -P ", command, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(true, false, false, false, false, FirewallBackend.UfwActive)]
    [InlineData(false, true, false, false, false, FirewallBackend.FirewalldActive)]
    [InlineData(false, false, true, false, false, FirewallBackend.NftablesActive)]
    [InlineData(false, false, false, true, false, FirewallBackend.IptablesWithPersistence)]
    [InlineData(false, false, false, false, true, FirewallBackend.IptablesWithoutPersistence)]
    public void ClassifyBackend_PicksTheStrictOutcome(
        bool ufw, bool firewalld, bool nft, bool persistence, bool iptablesOnly, FirewallBackend expected)
    {
        Assert.Equal(expected, FirewallPlan.ClassifyBackend(
            iptablesPresent: iptablesOnly || persistence,
            persistencePresent: persistence,
            ufwActive: ufw,
            firewalldActive: firewalld,
            nftRulesetPresent: nft,
            ip6tablesPresent: true));
    }
}

public sealed class FirewallServiceTests : IDisposable
{
    private readonly TestPathProvider _paths;
    private readonly FakeSshService _ssh = new() { Connected = true };
    private readonly FirewallService _service;

    public FirewallServiceTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-fw-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
        var settings = new SettingsService(_paths);
        settings.Current.Vps.Host = "203.0.113.10";
        _service = new FirewallService(_ssh, settings);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_paths.ProgramDataDir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task DryRun_AddsNoRule()
    {
        var result = await _service.ApplyBlock443Async(dryRun: true, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Dry Run", result.Detail);
        Assert.Empty(_ssh.Ipv4Rules);
        Assert.Empty(_ssh.Ipv6Rules);
    }

    [Fact]
    public async Task Apply_Blocks443OnBothFamilies_AndPersists()
    {
        var result = await _service.ApplyBlock443Async(dryRun: false, CancellationToken.None);

        Assert.True(result.Success, result.Error + result.Detail);
        Assert.Contains(WellKnown.FirewallRuleComment, _ssh.PersistedV4Rules);
        Assert.Contains(WellKnown.FirewallRuleComment, _ssh.PersistedV6Rules);

        var state = await _service.GetRuleStateAsync(CancellationToken.None);
        Assert.True(state.Ipv4RulePresent);
        Assert.True(state.Ipv6RulePresent);
        Assert.True(state.PersistedIpv4);
        Assert.True(state.PersistedIpv6);
    }

    [Fact]
    public async Task Apply_IsIdempotent_NoDuplicateRules()
    {
        await _service.ApplyBlock443Async(dryRun: false, CancellationToken.None);
        await _service.ApplyBlock443Async(dryRun: false, CancellationToken.None);

        Assert.Equal(1, _ssh.Ipv4Rules.Count);
        Assert.Equal(1, _ssh.Ipv6Rules.Count);
    }

    [Fact]
    public async Task Apply_PreservesExistingRulesOfBothFamilies()
    {
        _ssh.Ipv4Rules.Add("-m conntrack --ctstate ESTABLISHED -j ACCEPT");
        _ssh.Ipv6Rules.Add("-m conntrack --ctstate ESTABLISHED -j ACCEPT");

        var result = await _service.ApplyBlock443Async(dryRun: false, CancellationToken.None);
        Assert.True(result.Success);

        Assert.Contains("-m conntrack --ctstate ESTABLISHED -j ACCEPT", _ssh.Ipv4Rules);
        Assert.Contains("-m conntrack --ctstate ESTABLISHED -j ACCEPT", _ssh.Ipv6Rules);
        Assert.Contains(WellKnown.FirewallRuleComment, _ssh.PersistedV4Rules);
    }

    [Fact]
    public async Task Apply_OnUfwActive_IsRefused_NothingChanges()
    {
        _ssh.FirewallProbeOutput = "Status: active\nFIREWALLD_ABSENT\nNFT_ABSENT\n";

        var result = await _service.ApplyBlock443Async(dryRun: false, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("ufw", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_ssh.Ipv4Rules);
    }

    [Fact]
    public async Task Apply_WithoutPersistenceTool_IsRefused()
    {
        _ssh.FirewallProbeOutput = "UFW_ABSENT\nFIREWALLD_ABSENT\nNFT_ABSENT\nNETFILTER_PERSISTENT_ABSENT\n";

        var result = await _service.ApplyBlock443Async(dryRun: false, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("Persistency", result.Error);
        Assert.Empty(_ssh.Ipv4Rules);
    }

    [Fact]
    public async Task Apply_WhenPersistenceSaveFails_RollsBackTheRule()
    {
        _ssh.NetfilterSaveSucceeds = false;

        var result = await _service.ApplyBlock443Async(dryRun: false, CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.RollbackPerformed);
        Assert.Empty(_ssh.Ipv4Rules);
        Assert.Empty(_ssh.Ipv6Rules);
    }

    [Fact]
    public async Task Rollback_RemovesOnlyOurRules()
    {
        _ssh.Ipv4Rules.Add("-m conntrack --ctstate ESTABLISHED -j ACCEPT");
        _ssh.Ipv6Rules.Add("-p udp --dport 500 -j ACCEPT");

        await _service.ApplyBlock443Async(dryRun: false, CancellationToken.None);
        var rollback = await _service.RollbackAsync(CancellationToken.None);

        Assert.True(rollback.Success, rollback.Error + rollback.Detail);
        Assert.DoesNotContain(WellKnown.FirewallRuleComment, string.Join("\n", _ssh.Ipv4Rules));
        Assert.Contains("-m conntrack --ctstate ESTABLISHED -j ACCEPT", _ssh.Ipv4Rules);
        Assert.Contains("-p udp --dport 500 -j ACCEPT", _ssh.Ipv6Rules);
        Assert.DoesNotContain(WellKnown.FirewallRuleComment, _ssh.PersistedV4Rules);
    }
}
