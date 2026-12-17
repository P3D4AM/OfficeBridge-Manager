using Xunit;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// End-to-end pipeline behavior of the 18-stage orchestrator with fakes:
/// happy path, failures, rollbacks, cancellation and re-deployment.
/// </summary>
public sealed class DeploymentOrchestratorTests
{
    [Fact]
    public async Task HappyPath_CompletesAllEighteenStages()
    {
        using var harness = new TestHarness();

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Error + Environment.NewLine + result.ErrorDetail);
        Assert.Equal(18, result.Stages.Count);
        Assert.All(result.Stages, s => Assert.Equal(StageStatus.Success, s.Status));

        // Remote side deployed with our own files.
        Assert.True(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
        Assert.True(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalUnitPath));

        // Local bridge config written by the (fake) bridge installer.
        Assert.True(File.Exists(harness.Paths.BridgeConfigPath));

        // Settings marked complete; a report was persisted.
        Assert.True(harness.Settings.Current.InitialSetupCompleted);
        Assert.NotEmpty(harness.Reports.LoadReports());
        Assert.Equal(1, harness.Interaction.SummaryRequests);
    }

    [Fact]
    public async Task FailureAtBridgeInstallation_RollsPortalBack()
    {
        using var harness = new TestHarness();
        harness.Bridge.FailInstall = true;

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(DeploymentStageId.BridgeInstallation, result.FailedStage);
        Assert.True(result.RollbackPerformed);
        // Fresh install: rollback removes the just-installed portal files.
        Assert.False(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
        Assert.False(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalUnitPath));
        Assert.Contains("rollback", harness.Bridge.Calls, StringComparer.Ordinal);
    }

    [Fact]
    public async Task InvalidConfig_FailsAtValidation_AndWritesNothing()
    {
        using var harness = new TestHarness();
        harness.Ssh.XrayTestSucceeds = false;

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(DeploymentStageId.ConfigValidation, result.FailedStage);
        Assert.False(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
        Assert.False(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalUnitPath));
        Assert.False(File.Exists(harness.Paths.BridgeConfigPath));
    }

    [Fact]
    public async Task PortalActivationFailure_RollsBackFreshInstall()
    {
        using var harness = new TestHarness();
        harness.Ssh.ServiceActive = false;

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(DeploymentStageId.PortalInstallation, result.FailedStage);
        // Fresh-install rollback leaves no files behind.
        Assert.False(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
        Assert.False(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalUnitPath));
        Assert.False(File.Exists(harness.Paths.BridgeConfigPath));
    }

    [Fact]
    public async Task SummaryRejected_AbortsBeforeAnyWrite()
    {
        using var harness = new TestHarness();
        harness.Interaction.ApproveSummary = false;

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(DeploymentStageId.DeploymentSummary, result.FailedStage);
        Assert.Empty(harness.Ssh.RemoteFiles);
        Assert.False(File.Exists(harness.Paths.BridgeConfigPath));
    }

    [Fact]
    public async Task SshFailure_FailsAtConnectStage()
    {
        using var harness = new TestHarness();
        harness.Ssh.RefuseConnection = true;

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(DeploymentStageId.SshConnect, result.FailedStage);
        Assert.Empty(harness.Ssh.RemoteFiles);
    }

    [Fact]
    public async Task CertificateKeyMismatch_BlocksDeploymentEarly()
    {
        using var harness = new TestHarness();
        harness.Certificates.Report = harness.Certificates.Report with { KeyMatchesCertificate = false };

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(DeploymentStageId.TlsCertificateInspection, result.FailedStage);
        Assert.Empty(harness.Ssh.RemoteFiles);
    }

    [Fact]
    public async Task EndToEndFailure_KeepsDeployment_ButFailsTheRun()
    {
        using var harness = new TestHarness();
        harness.E2E.Result = new EndToEndResult
        {
            Success = false,
            HttpCode = null,
            Detail = "هیچ پاسخی دریافت نشد.",
            FailureComponent = TunnelFailureComponent.ReverseHandshake,
        };

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(DeploymentStageId.EndToEndTest, result.FailedStage);
        // Everything stays installed for troubleshooting; no rollback happens.
        Assert.False(result.RollbackPerformed);
        Assert.True(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
    }

    [Fact]
    public async Task Progress_ReportsEveryStage()
    {
        using var harness = new TestHarness();
        var reported = new List<StageProgress>();

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current,
            new Progress<StageProgress>(p => reported.Add(p)),
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(18, reported.Count(p => p.Phase == StagePhase.Started));
        Assert.Equal(18, reported.Count(p => p.Phase == StagePhase.Completed));
    }

    [Fact]
    public async Task Redeployment_IsIdempotent_AndCreatesBackups()
    {
        using var harness = new TestHarness();

        var first = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);
        Assert.True(first.Success);

        var second = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.True(second.Success, second.Error + Environment.NewLine + second.ErrorDetail);
        // The same UUID is reused — no drift between sides.
        Assert.Equal(
            harness.Settings.Current.ProfileUuid.ToString(),
            second.Stages
                .Single(s => s.Stage == DeploymentStageId.UuidGeneration).Message!
                .Split(':')[^1].Trim());
        // Pre-deployment backup was captured for the second run.
        Assert.NotEmpty(await harness.Backups.ListBackupsAsync());
    }

    [Fact]
    public async Task ElevatedWindowsRequirement_BlocksDeployment()
    {
        using var harness = new TestHarness();
        harness.System.IsElevated = false;

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(DeploymentStageId.WindowsOsDetect, result.FailedStage);
    }
}
