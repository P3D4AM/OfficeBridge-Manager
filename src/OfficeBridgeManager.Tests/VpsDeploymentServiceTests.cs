using Xunit;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Infrastructure.Storage;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// The REAL VpsDeploymentService against the fake SSH server — proving the
/// safety mechanics: staging, validation, atomic swap, rollback.
/// </summary>
public sealed class VpsDeploymentServiceTests : IDisposable
{
    private readonly TestPathProvider _paths;
    private readonly FakeSshService _ssh;
    private readonly SettingsService _settings;
    private readonly Core.Logic.XrayConfigService _configs;
    private readonly Infrastructure.Remote.VpsDeploymentService _vps;

    public VpsDeploymentServiceTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-vps-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
        _ssh = new FakeSshService { Connected = true };
        _settings = new SettingsService(_paths);
        _configs = new Core.Logic.XrayConfigService(_paths);
        _vps = new Infrastructure.Remote.VpsDeploymentService(_ssh, _configs, _settings, _paths);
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

    private DeploymentContext Context(string? config = null)
    {
        var settings = _settings.Current;
        return new DeploymentContext
        {
            Settings = settings,
            ProfileUuid = settings.ProfileUuid,
            PortalConfigJson = config ?? _configs.GeneratePortalConfig(settings, settings.ProfileUuid),
            PortalUnitContent = _configs.GeneratePortalSystemdUnit(settings),
        };
    }

    [Fact]
    public async Task InstallPortal_WritesConfigAndUnit_AndActivatesService()
    {
        var result = await _vps.InstallPortalAsync(Context(), CancellationToken.None);

        Assert.True(result.Success, result.Error ?? result.Detail);
        Assert.True(_ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
        Assert.True(_ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalUnitPath));
        // No staging leftovers.
        Assert.DoesNotContain(_ssh.RemoteFiles.Keys, k => k.EndsWith(".new", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InstallPortal_FailsWhenConfigIsRejectedByXray_AndWritesNothing()
    {
        _ssh.XrayTestSucceeds = false;

        var result = await _vps.InstallPortalAsync(Context("{ invalid json"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(_ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
        Assert.False(_ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalUnitPath));
        Assert.True(result.RollbackPerformed);
    }

    [Fact]
    public async Task InstallPortal_FailsToActivate_RollsBackFreshInstall()
    {
        _ssh.ServiceActive = false;

        var result = await _vps.InstallPortalAsync(Context(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.RollbackPerformed);
        // Fresh install rollback leaves nothing behind.
        Assert.False(_ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
        Assert.False(_ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalUnitPath));
    }

    [Fact]
    public async Task InstallPortal_RefusesToReplaceForeignConfig()
    {
        _ssh.RemoteFiles[WellKnown.RemotePortalConfigPath] = "{ \"log\": {} }";

        var result = await _vps.InstallPortalAsync(Context(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("{ \"log\": {} }", _ssh.RemoteFiles[WellKnown.RemotePortalConfigPath]);
    }

    [Fact]
    public async Task InstallPortal_RefusesToReplaceForeignUnit()
    {
        _ssh.RemoteFiles[WellKnown.RemotePortalUnitPath] = "[Unit]\nDescription=Foreign thing\n";

        var result = await _vps.InstallPortalAsync(Context(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("[Unit]\nDescription=Foreign thing\n", _ssh.RemoteFiles[WellKnown.RemotePortalUnitPath]);
    }

    [Fact]
    public async Task InstallPortal_ReplacesExistingOwnConfigAtomically()
    {
        var oldConfig = _configs.GeneratePortalConfig(_settings.Current, Guid.NewGuid());
        _ssh.RemoteFiles[WellKnown.RemotePortalConfigPath] = oldConfig;

        var result = await _vps.InstallPortalAsync(Context(), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.NotEqual(oldConfig, _ssh.RemoteFiles[WellKnown.RemotePortalConfigPath]);
    }

    [Fact]
    public async Task ValidatePortalConfigOnVps_ValidatesInTempFileAndCleansUp()
    {
        var config = _configs.GeneratePortalConfig(_settings.Current, Guid.NewGuid());

        var outcome = await _vps.ValidatePortalConfigOnVpsAsync(config, CancellationToken.None);

        Assert.True(outcome.IsValid);
        Assert.Empty(_ssh.RemoteFiles);
    }

    [Fact]
    public async Task PortAvailability_ForeignListener_BlocksDeployment()
    {
        _ssh.SsOutput = "LISTEN 0 128 0.0.0.0:2443 0.0.0.0:* users:((\"nginx\",pid=1,fd=6))";

        var report = await _vps.CheckPortAvailabilityAsync(CancellationToken.None);

        Assert.False(report.PortalPortFree);
        Assert.Contains(report.OccupiedDetails, d => d.Contains("nginx", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PortAvailability_OurOwnRunningPortal_AllowsRedeploy()
    {
        _ssh.SsOutput = """
            LISTEN 0 128 0.0.0.0:2443 0.0.0.0:* users:(("xray",pid=999,fd=6))
            LISTEN 0 128 127.0.0.1:18080 0.0.0.0:* users:(("xray",pid=999,fd=7))
            """;

        var report = await _vps.CheckPortAvailabilityAsync(CancellationToken.None);

        Assert.True(report.PortalPortFree);
        Assert.True(report.TunnelPortFree);
    }

    [Fact]
    public async Task PortAvailability_OurPortsAreFree_ByDefault()
    {
        var report = await _vps.CheckPortAvailabilityAsync(CancellationToken.None);

        Assert.True(report.PortalPortFree);
        Assert.True(report.TunnelPortFree);
    }

    [Fact]
    public async Task RollbackPortal_WithBackup_RestoresPreviousConfig()
    {
        var previousConfig = _configs.GeneratePortalConfig(_settings.Current, Guid.NewGuid());
        var entry = new BackupEntry
        {
            Id = "20261218-000000-test",
            CreatedAtUtc = DateTime.UtcNow,
            Files = new Dictionary<string, string> { ["portal.json"] = "portal.json" },
            Source = "test",
        };
        var backupDir = Path.Combine(_paths.BackupsDir, entry.Id);
        Directory.CreateDirectory(backupDir);
        await File.WriteAllTextAsync(Path.Combine(backupDir, "portal.json"), previousConfig);

        // Deploy new, then roll back to the stored version.
        var install = await _vps.InstallPortalAsync(Context(), CancellationToken.None);
        Assert.True(install.Success);

        var rollback = await _vps.RollbackPortalAsync(entry, CancellationToken.None);

        Assert.True(rollback.Success);
        Assert.Equal(previousConfig, _ssh.RemoteFiles[WellKnown.RemotePortalConfigPath]);
    }

    [Fact]
    public async Task RollbackPortal_WithoutBackup_RemovesDeployment()
    {
        var install = await _vps.InstallPortalAsync(Context(), CancellationToken.None);
        Assert.True(install.Success);

        var rollback = await _vps.RollbackPortalAsync(null, CancellationToken.None);

        Assert.True(rollback.Success);
        Assert.False(_ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
        Assert.False(_ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalUnitPath));
    }
}
