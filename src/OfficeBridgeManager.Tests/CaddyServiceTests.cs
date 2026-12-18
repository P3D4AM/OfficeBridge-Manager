using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Infrastructure.Remote;
using OfficeBridgeManager.Infrastructure.Storage;
using Xunit;

namespace OfficeBridgeManager.Tests;

/// <summary>Caddyfile merging and the Caddy service over the fake transport.</summary>
public sealed class CaddyfileMergeTests
{
    [Fact]
    public void ManagedBlocks_CarryBothListeners()
    {
        var blocks = CaddyfileMerge.BuildManagedBlocks("office.example.com", 8443, 18080);

        Assert.Contains(WellKnown.CaddyManagedBlockBegin, blocks);
        Assert.Contains(WellKnown.CaddyManagedBlockEnd, blocks);
        Assert.Contains("office.example.com {", blocks);
        Assert.Contains("https://office.example.com:8443 {", blocks);
        Assert.Contains("bind 127.0.0.1", blocks);
        Assert.Contains("reverse_proxy 127.0.0.1:18080", blocks);
    }

    [Fact]
    public void MergeIntoEmptyFile_AppendsManagedBlocks()
    {
        var (content, changed, changes) = CaddyfileMerge.Merge(string.Empty, "office.example.com", 8443, 18080);

        Assert.True(changed);
        Assert.Contains(WellKnown.CaddyManagedBlockBegin, content);
        Assert.Single(changes);
    }

    [Fact]
    public void MergePreservesForeignSites_AndIsIdempotent()
    {
        var current = """
            other.example.com {
            	reverse_proxy 127.0.0.1:9000
            }
            """;

        var (first, changed, _) = CaddyfileMerge.Merge(current, "office.example.com", 8443, 18080);
        Assert.True(changed);
        Assert.Contains("other.example.com {", first);

        var (second, changedAgain, _) = CaddyfileMerge.Merge(first, "office.example.com", 8443, 18080);
        Assert.False(changedAgain);
        Assert.Equal(first, second);
        Assert.Contains("other.example.com {", second);
    }

    [Fact]
    public void MergeReplacesOnlyOurBlock_WhenSettingsChanged()
    {
        var first = CaddyfileMerge.BuildManagedBlocks("office.example.com", 8443, 18080);
        var file = "foreign.site {\n}\n\n" + first + "\n";

        var (updated, changed, _) = CaddyfileMerge.Merge(file, "office.example.com", 8444, 18081);
        Assert.True(changed);
        Assert.Contains("https://office.example.com:8444", updated);
        Assert.Contains("reverse_proxy 127.0.0.1:18081", updated);
        Assert.Contains("foreign.site {", updated);
        Assert.DoesNotContain(":8443 {", updated);
    }

    [Fact]
    public void BeginWithoutEnd_IsRefused()
    {
        var broken = "some site {\n}\n" + WellKnown.CaddyManagedBlockBegin + "\nrest of file";
        var (content, changed, changes) = CaddyfileMerge.Merge(broken, "office.example.com", 8443, 18080);

        Assert.False(changed);
        Assert.Equal(broken, content);
        Assert.Contains("مبهم", changes[0]);
    }
}

public sealed class CaddyServiceTests : IDisposable
{
    private readonly TestPathProvider _paths;
    private readonly FakeSshService _ssh = new() { Connected = true };
    private readonly SettingsService _settings;
    private readonly CaddyService _service;

    public CaddyServiceTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-caddy-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
        _settings = new SettingsService(_paths);

        var s = _settings.Current;
        s.Vps.Host = "203.0.113.10";
        s.Integration.Domain = "office.example.com";
        s.Integration.InternalHttpsPort = 8443;

        _service = new CaddyService(_ssh, _settings);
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
    public async Task Detect_ReadsVersionAndCaddyfile()
    {
        _ssh.RemoteFiles[WellKnown.CaddyDefaultCaddyfilePath] = "site {\n}\n";
        var snapshot = await _service.DetectAsync(CancellationToken.None);

        Assert.True(snapshot.Installed);
        Assert.Equal("v2.10.2", snapshot.Version);
        Assert.Equal(WellKnown.CaddyDefaultCaddyfilePath, snapshot.CaddyfilePath);
        Assert.True(snapshot.FileExists);
        Assert.False(snapshot.OurBlocksPresent);
    }

    [Fact]
    public async Task Apply_MergesValidatesReloadsAndKeepsOtherSites()
    {
        _ssh.RemoteFiles[WellKnown.CaddyDefaultCaddyfilePath] = "other.example.com {\n\treverse_proxy 127.0.0.1:9000\n}\n";

        var result = await _service.ApplyAsync(CancellationToken.None);

        Assert.True(result.Success, result.Error + result.Detail);
        var file = _ssh.RemoteFiles[WellKnown.CaddyDefaultCaddyfilePath];
        Assert.Contains(WellKnown.CaddyManagedBlockBegin, file);
        Assert.Contains("other.example.com {", file);
        Assert.Contains(_ssh.CommandLog, c => c.StartsWith("caddy validate", StringComparison.Ordinal));
        Assert.Contains(_ssh.CommandLog, c => c.StartsWith("caddy reload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Apply_WhenValidationFails_LeavesTheFileUntouched()
    {
        _ssh.CaddyValidateSucceeds = false;
        _ssh.RemoteFiles[WellKnown.CaddyDefaultCaddyfilePath] = "other.example.com {\n}\n";

        var result = await _service.ApplyAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("other.example.com {\n}\n", _ssh.RemoteFiles[WellKnown.CaddyDefaultCaddyfilePath]);
    }

    [Fact]
    public async Task Apply_WhenReloadFails_RollsTheCaddyfileBack()
    {
        _ssh.CaddyReloadSucceeds = false;
        _ssh.RemoteFiles[WellKnown.CaddyDefaultCaddyfilePath] = "other.example.com {\n}\n";

        var result = await _service.ApplyAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.RollbackPerformed);
        Assert.Equal("other.example.com {\n}\n", _ssh.RemoteFiles[WellKnown.CaddyDefaultCaddyfilePath]);
    }

    [Fact]
    public async Task InspectInternalCertificate_ReadsExpiryAndPort80()
    {
        _ssh.SsOutput = "LISTEN 0 128 0.0.0.0:80 0.0.0.0:* users:((\"caddy\",pid=1,fd=6))";
        var report = await _service.InspectInternalCertificateAsync(CancellationToken.None);

        Assert.True(report.ListenerReachable);
        Assert.True(report.DaysRemaining > 0);
        Assert.True(report.Port80Listening);
        Assert.Contains("HTTP-01", report.Detail);
    }
}
