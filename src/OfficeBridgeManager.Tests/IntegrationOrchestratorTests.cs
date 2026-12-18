using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;
using Xunit;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// End-to-end behaviour of the 20-stage Sanaei-integration pipeline against
/// the full fake stack: happy path, loud failures on unsupported components,
/// user-approval gating and rollbacks.
/// </summary>
public sealed class IntegrationOrchestratorTests
{
    [Fact]
    public async Task HappyPath_CompletesAllTwentyStages_AndAppliesEveryLayer()
    {
        using var harness = new IntegrationTestHarness();

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.True(result.Success, result.Error + Environment.NewLine + result.ErrorDetail);
        Assert.Equal(20, result.Stages.Count);
        Assert.All(result.Stages, s => Assert.Equal(IntegrationStageStatus.Success, s.Status));

        // X-UI template carries our outbound + rule.
        var template = harness.Ssh.SanaeiSettings[WellKnown.SanaeiXrayTemplateKey];
        Assert.Contains(WellKnown.SanaeiOutboundTag, template, StringComparison.Ordinal);
        Assert.Contains("full:office.example.com", template, StringComparison.Ordinal);

        // Caddyfile has our managed blocks.
        Assert.True(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.CaddyDefaultCaddyfilePath));
        Assert.Contains(WellKnown.CaddyManagedBlockBegin,
            harness.Ssh.RemoteFiles[WellKnown.CaddyDefaultCaddyfilePath], StringComparison.Ordinal);

        // Firewall rules exist in both families and are persisted.
        Assert.NotEmpty(harness.Ssh.Ipv4Rules);
        Assert.NotEmpty(harness.Ssh.Ipv6Rules);
        Assert.Contains(WellKnown.FirewallRuleComment, harness.Ssh.PersistedV4Rules);

        // The dedicated portal (reverse tunnel host) is installed.
        Assert.True(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));

        // Bridge config written by the fake installer.
        Assert.True(File.Exists(harness.Paths.BridgeConfigPath));

        // The user was asked for the x-ui restart confirmation explicitly.
        Assert.Contains("x-ui", harness.Interaction.RestartConfirmations);

        // Settings marked complete; a report was persisted.
        Assert.True(harness.Settings.Current.InitialSetupCompleted);
        Assert.NotEmpty(harness.Reports.LoadReports());
    }

    [Fact]
    public async Task UnsupportedPanelVersion_StopsLoudly_AtDetectionStage()
    {
        using var harness = new IntegrationTestHarness();
        harness.Ssh.PanelVersion = "9.9.9";

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(IntegrationStageId.SanaeiDetection, result.FailedStage);
        Assert.Contains("پشتیبانی نمی‌شود", result.Error);
        // Nothing was written anywhere.
        Assert.Empty(harness.Ssh.RemoteFiles.Where(f => f.Key.StartsWith("/var/backups", StringComparison.Ordinal)));
        Assert.Empty(harness.Ssh.Ipv4Rules);
    }

    [Fact]
    public async Task SelectedInboundMissing_InteractivePickConfirmsAValidInbound()
    {
        using var harness = new IntegrationTestHarness();
        harness.Settings.Current.Integration.SelectedInboundTag = "no-such-inbound";

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        // The wizard asked for the user's choice and the (fake) user picked a
        // valid enabled VLESS inbound — the run continues with that tag.
        Assert.True(result.Success, result.Error + Environment.NewLine + result.ErrorDetail);
        Assert.Single(harness.Interaction.InboundSelectionRequests);
        Assert.Equal("in-443-tcp", harness.Settings.Current.Integration.SelectedInboundTag);
    }

    [Fact]
    public async Task InboundSelectionAborted_StopsAtSelectionStage()
    {
        using var harness = new IntegrationTestHarness();
        // An INVALID (but non-empty) tag passes validation, prompts the user
        // at stage 8, and the user aborts the choice there.
        harness.Settings.Current.Integration.SelectedInboundTag = "no-such-inbound";
        harness.Interaction.InboundChoiceAborts = true;

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(IntegrationStageId.SanaeiInboundSelection, result.FailedStage);
        Assert.Contains("لغو شد", result.Error);
    }

    [Fact]
    public async Task DomainNotPointingAtVps_StopsAtDnsPointingStage()
    {
        using var harness = new IntegrationTestHarness();
        harness.DomainCheck.Report = harness.DomainCheck.Report with
        {
            PointsAtVps = false,
            Detail = "رکوردهای دامنه: 192.0.2.55 — به آدرس VPS اشاره نمی‌کند.",
        };

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(IntegrationStageId.DnsPointingCheck, result.FailedStage);
        Assert.NotNull(result.ErrorDetail);
        Assert.Contains("اشاره نمی‌کند", result.ErrorDetail);
    }

    [Fact]
    public async Task MissingCaddy_StopsLoudly_AtPreviewStage()
    {
        using var harness = new IntegrationTestHarness();
        harness.Ssh.CaddyVersionOutput = "";

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(IntegrationStageId.CaddyFirewallPreview, result.FailedStage);
        Assert.Contains("Caddy", result.Error);
    }

    [Fact]
    public async Task RestartConfirmationDenied_StopsAtApproval_NothingChanged()
    {
        using var harness = new IntegrationTestHarness();
        harness.Interaction.ApproveServiceRestart = false;

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(IntegrationStageId.UserApproval, result.FailedStage);

        // The X-UI template was never touched.
        Assert.Equal(SanaeiFixture.DefaultTemplate, harness.Ssh.SanaeiSettings[WellKnown.SanaeiXrayTemplateKey]);
        Assert.Empty(harness.Ssh.Ipv4Rules);
        Assert.False(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
    }

    [Fact]
    public async Task SummaryRejected_AbortsBeforeAnyWrite()
    {
        using var harness = new IntegrationTestHarness();
        harness.Interaction.ApproveSummary = false;

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(IntegrationStageId.DiffSummaryConfirmation, result.FailedStage);
        Assert.Equal(SanaeiFixture.DefaultTemplate, harness.Ssh.SanaeiSettings[WellKnown.SanaeiXrayTemplateKey]);
        Assert.Empty(harness.Ssh.Ipv4Rules);
    }

    [Fact]
    public async Task BridgeFailure_RollsBackPortalAndTemplate()
    {
        using var harness = new IntegrationTestHarness();
        harness.Bridge.FailInstall = true;

        var result = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(IntegrationStageId.BridgeInstallation, result.FailedStage);
        Assert.True(result.RollbackPerformed);

        // The portal was rolled back and the X-UI template restored.
        Assert.False(harness.Ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
        Assert.Equal(SanaeiFixture.DefaultTemplate, harness.Ssh.SanaeiSettings[WellKnown.SanaeiXrayTemplateKey]);
    }

    [Fact]
    public async Task RerunIsIdempotent_NoDuplicateArtifacts()
    {
        using var harness = new IntegrationTestHarness();

        var first = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);
        Assert.True(first.Success, first.Error);

        var second = await harness.Orchestrator.DeployAsync(
            harness.Settings.Current, progress: null, CancellationToken.None);

        Assert.True(second.Success, second.Error + Environment.NewLine + second.ErrorDetail);

        // No duplicate firewall rules, no duplicate outbound/rule in the template.
        Assert.Single(harness.Ssh.Ipv4Rules);
        Assert.Single(harness.Ssh.Ipv6Rules);
        var template = System.Text.Json.Nodes.JsonNode.Parse(
            harness.Ssh.SanaeiSettings[WellKnown.SanaeiXrayTemplateKey])!.AsObject();
        Assert.Single(template["outbounds"]!.AsArray()
            .Where(o => string.Equals(o!["tag"]?.GetValue<string>(), WellKnown.SanaeiOutboundTag, StringComparison.Ordinal)));
        Assert.Single(template["routing"]!["rules"]!.AsArray()
            .Where(r => string.Equals(r!["outboundTag"]?.GetValue<string>(), WellKnown.SanaeiOutboundTag, StringComparison.Ordinal)));
    }
}
