using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Infrastructure.Remote;
using OfficeBridgeManager.Infrastructure.Storage;
using Xunit;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// The Sanaei service over the fake SSH transport: detection, backup,
/// transactional apply, restart gating and rollback — the fake panel is the
/// generic SanaeiFixture.
/// </summary>
public sealed class SanaeiServiceTests : IDisposable
{
    private readonly TestPathProvider _paths;
    private readonly FakeSshService _ssh = new() { Connected = true };
    private readonly SettingsService _settings;
    private readonly SanaeiService _service;

    public SanaeiServiceTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-sanaei-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
        _settings = new SettingsService(_paths);

        var s = _settings.Current;
        s.Vps.Host = "203.0.113.10";
        s.Integration.Mode = IntegrationMode.SanaeiIntegration;
        s.Integration.Domain = "office.example.com";
        s.Integration.SelectedInboundTag = "in-443-tcp";
        s.Integration.InternalHttpsPort = 8443;

        _service = new SanaeiService(_ssh, _settings, _paths);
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
    public async Task Detect_RecognizesTheSupportedPanel()
    {
        var snapshot = await _service.DetectAsync(CancellationToken.None);

        Assert.True(snapshot.PanelBinaryFound);
        Assert.Equal("3.12.0", snapshot.PanelVersion);
        Assert.Equal(SanaeiSupport.Supported, snapshot.Support);
        Assert.True(snapshot.DbReadable);
        Assert.True(snapshot.Sqlite3Available);
        Assert.True(snapshot.TemplateKeyExists);
        Assert.Equal(1, snapshot.TemplateKeyRowCount);
        Assert.NotNull(snapshot.TemplateJson);
        Assert.Equal(4, snapshot.Inbounds.Count);
        Assert.Equal(2, snapshot.Inbounds.Single(i => i.Tag == "in-443-tcp").ClientCount);
        Assert.True(snapshot.ChangesAllowed);
    }

    [Theory]
    [InlineData("3.13.0", SanaeiSupport.Unverified)]
    [InlineData("2.4.0", SanaeiSupport.Unverified)]
    [InlineData("", SanaeiSupport.Unknown)]
    public async Task UnknownOrNewerVersions_AreNotSupported_NoGuesses(string version, SanaeiSupport expected)
    {
        _ssh.PanelVersion = version;
        var snapshot = await _service.DetectAsync(CancellationToken.None);

        Assert.Equal(expected, snapshot.Support);
        Assert.False(snapshot.ChangesAllowed);
        Assert.NotNull(snapshot.Detail);
        Assert.Contains("تغییرات غیرفعال", snapshot.Detail);
    }

    [Fact]
    public async Task BuildPlan_MergesIntoTheTemplate()
    {
        var snapshot = await _service.DetectAsync(CancellationToken.None);
        var plan = await _service.BuildMergePlanAsync(snapshot, CancellationToken.None);

        Assert.Null(plan.Conflict);
        Assert.True(plan.NeedsChanges);
        Assert.Contains(plan.Changes, c => c.Contains(WellKnown.SanaeiOutboundTag));
    }

    [Fact]
    public async Task ValidateCandidate_PassesOnTheFixture()
    {
        var snapshot = await _service.DetectAsync(CancellationToken.None);
        var plan = await _service.BuildMergePlanAsync(snapshot, CancellationToken.None);

        var validation = await _service.ValidateCandidateAsync(snapshot, plan, CancellationToken.None);
        Assert.True(validation.IsValid, validation.Output + validation.Error);
    }

    [Fact]
    public async Task Apply_WithoutRestartConfirmation_IsRefused()
    {
        var snapshot = await _service.DetectAsync(CancellationToken.None);
        var plan = await _service.BuildMergePlanAsync(snapshot, CancellationToken.None);

        var apply = await _service.ApplyAsync(snapshot, plan, restartConfirmed: false, CancellationToken.None);

        Assert.False(apply.Success);
        Assert.Contains("تأیید", apply.Error);
        // Nothing was touched.
        Assert.Equal(SanaeiFixture.DefaultTemplate, _ssh.SanaeiSettings[WellKnown.SanaeiXrayTemplateKey]);
        Assert.Empty(_ssh.SanaeiBackups);
    }

    [Fact]
    public async Task Apply_BackupsThenTransactionallyUpdatesOnlyTheTemplateRow()
    {
        var snapshot = await _service.DetectAsync(CancellationToken.None);
        var plan = await _service.BuildMergePlanAsync(snapshot, CancellationToken.None);

        var apply = await _service.ApplyAsync(snapshot, plan, restartConfirmed: true, CancellationToken.None);

        Assert.True(apply.Success, apply.Error + apply.Detail);

        // Backup taken through the SQLite Backup API.
        Assert.Single(_ssh.SanaeiBackups.Values);

        // The template row now carries our outbound.
        var updated = _ssh.SanaeiSettings[WellKnown.SanaeiXrayTemplateKey];
        Assert.Contains(WellKnown.SanaeiOutboundTag, updated, StringComparison.Ordinal);
        Assert.Contains("full:office.example.com", updated, StringComparison.Ordinal);

        // The panel service restart happened with user confirmation.
        Assert.Contains(_ssh.CommandLog, c => c.Contains("systemctl restart 'x-ui'", StringComparison.Ordinal));

        // The generated config of the panel carries the new outbound.
        Assert.Contains(WellKnown.SanaeiOutboundTag,
            _ssh.RemoteFiles[WellKnown.SanaeiGeneratedConfigPath], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Apply_IdempotentRerun_ReportsNoChanges()
    {
        var snapshot = await _service.DetectAsync(CancellationToken.None);
        var plan = await _service.BuildMergePlanAsync(snapshot, CancellationToken.None);
        var first = await _service.ApplyAsync(snapshot, plan, restartConfirmed: true, CancellationToken.None);
        Assert.True(first.Success);

        var snapshot2 = await _service.DetectAsync(CancellationToken.None);
        var plan2 = await _service.BuildMergePlanAsync(snapshot2, CancellationToken.None);
        Assert.False(plan2.NeedsChanges);

        var second = await _service.ApplyAsync(snapshot2, plan2, restartConfirmed: true, CancellationToken.None);
        Assert.True(second.Success);
        Assert.Contains("بدون ایجاد مورد تکراری", second.Detail);
    }

    [Fact]
    public async Task Apply_WhenPanelFailsToRegenerate_RollsTheTemplateBack()
    {
        // The generated config of the panel never picks up our outbound → the
        // post-restart verification fails and the old template must return.
        _ssh.RemoteFiles[WellKnown.SanaeiGeneratedConfigPath] = "{\"outbounds\":[]}";
        _ssh.SanaeiRegeneratesConfig = false;

        var snapshot = await _service.DetectAsync(CancellationToken.None);
        var plan = await _service.BuildMergePlanAsync(snapshot, CancellationToken.None);
        var apply = await _service.ApplyAsync(snapshot, plan, restartConfirmed: true, CancellationToken.None);

        Assert.False(apply.Success);
        Assert.True(apply.RollbackPerformed);
        Assert.Equal(SanaeiFixture.DefaultTemplate, _ssh.SanaeiSettings[WellKnown.SanaeiXrayTemplateKey]);
    }

    [Fact]
    public async Task Rollback_RestoresTheTemplateValueFromTheBackup()
    {
        var snapshot = await _service.DetectAsync(CancellationToken.None);
        var plan = await _service.BuildMergePlanAsync(snapshot, CancellationToken.None);
        var apply = await _service.ApplyAsync(snapshot, plan, restartConfirmed: true, CancellationToken.None);
        Assert.True(apply.Success);

        // The backup path is returned by the apply result (detail carries it).
        var backupPath = _ssh.SanaeiBackups.Keys.Single();
        var rollback = await _service.RollbackAsync(backupPath, CancellationToken.None);

        Assert.True(rollback.Success, rollback.Error + rollback.Detail);
        Assert.Equal(SanaeiFixture.DefaultTemplate, _ssh.SanaeiSettings[WellKnown.SanaeiXrayTemplateKey]);
    }

    [Fact]
    public async Task GetPanelServiceStatus_ReportsThroughSystemctl()
    {
        var status = await _service.GetPanelServiceStatusAsync(CancellationToken.None);
        Assert.Equal(ManagedServiceKind.SanaeiPanel, status.Kind);
        Assert.Equal(ServiceState.Running, status.State);
    }
}
