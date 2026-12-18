using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfficeBridgeManager.App.Services;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.App.ViewModels;

/// <summary>One row of the wizard step list (works for both pipelines).</summary>
public partial class WizardStepViewModel : ObservableObject
{
    [ObservableProperty]
    private StageStatus _status = StageStatus.NotRun;

    [ObservableProperty]
    private string? _message;

    public required string Title { get; init; }

    public required string Description { get; init; }

    public string StatusText => Status switch
    {
        StageStatus.NotRun => "در انتظار",
        StageStatus.Running => "در حال اجرا",
        StageStatus.Success => "انجام شد",
        StageStatus.Warning => "با هشدار",
        StageStatus.Failed => "خطا",
        StageStatus.AwaitingUser => "منتظر شما",
        _ => "—",
    };
}

/// <summary>
/// The first-run wizard. v0.2.0: TWO pipelines — the classic 18-stage
/// dedicated portal, and the new 20-stage Sanaei integration mode which
/// reuses the users' existing inbound. All heavy work runs in the background;
/// user interactions (host key / summary / inbound selection) surface as
/// in-page panels; the x-ui restart is confirmed through a modal warning.
/// </summary>
public partial class WizardViewModel : ViewModelBase
{
    private readonly DeploymentOrchestrator _orchestrator;
    private readonly IntegrationOrchestrator _integration;
    private readonly ISettingsService _settings;
    private readonly UiDeploymentInteraction _interaction;
    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;
    private CancellationTokenSource? _cts;

    public ObservableCollection<WizardStepViewModel> Steps { get; } = new();

    [ObservableProperty]
    private string _logText = string.Empty;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private WizardStepViewModel? _currentStep;

    [ObservableProperty]
    private IntegrationMode _mode;

    [ObservableProperty]
    private string? _resultText;

    [ObservableProperty]
    private bool _resultIsSuccess;

    [ObservableProperty]
    private HostKeyFingerprintInfo? _pendingHostKey;

    [ObservableProperty]
    private string? _summaryText;

    [ObservableProperty]
    private string? _summaryPortalConfig;

    [ObservableProperty]
    private string? _summaryBridgeConfig;

    /// <summary>Inbounds detected on the panel, offered for selection.</summary>
    [ObservableProperty]
    private IReadOnlyList<SanaeiInboundInfo>? _pendingInboundChoices;

    private TaskCompletionSource<string?>? _inboundTcs;

    public bool IsIntegrationMode => Mode == IntegrationMode.SanaeiIntegration;

    public string ModeText => IsIntegrationMode
        ? "یکپارچه‌سازی با Inbound موجود سنایی (کاربران فعلی، بدون Credential جدید)"
        : "Portal اختصاصی (حالت v0.1.0)";

    public string Domain => _settings.Current.Integration.Domain;

    public bool HasDomain => !string.IsNullOrWhiteSpace(Domain);

    public bool CanRun => !IsRunning;

    public WizardViewModel(
        DeploymentOrchestrator orchestrator,
        IntegrationOrchestrator integration,
        ISettingsService settings,
        UiDeploymentInteraction interaction)
    {
        _orchestrator = orchestrator;
        _integration = integration;
        _settings = settings;
        _interaction = interaction;

        _interaction.HostKeyDecisionRequested += OnHostKeyDecisionRequested;
        _interaction.SummaryApprovalRequested += OnSummaryApprovalRequested;
        _interaction.InboundSelectionRequested += OnInboundSelectionRequested;

        Mode = settings.Current.Integration.Mode;
        RebuildSteps();
    }

    partial void OnModeChanged(IntegrationMode value)
    {
        RebuildSteps();
        OnPropertyChanged(nameof(IsIntegrationMode));
        OnPropertyChanged(nameof(ModeText));
    }

    /// <summary>The active step list for the selected mode (18 or 20 stages).</summary>
    private void RebuildSteps()
    {
        Steps.Clear();

        IEnumerable<(string Title, string Description, bool RequiresUserAction)> stageInfos = IsIntegrationMode
            ? IntegrationStageCatalog.All.Select(s => (s.Title, s.Description, s.RequiresUserAction))
            : DeploymentStageCatalog.All.Select(s => (s.Title, s.Description, s.RequiresUserAction));

        foreach (var info in stageInfos)
        {
            Steps.Add(new WizardStepViewModel
            {
                Title = info.Title,
                Description = info.Description,
            });
        }

        OnPropertyChanged(nameof(Steps));
        OnPropertyChanged(nameof(Domain));
        OnPropertyChanged(nameof(HasDomain));
    }

    [RelayCommand]
    private async Task RunAsync()
    {
        if (IsRunning)
        {
            return;
        }

        // The chosen mode is persisted so the next run (and the dashboard)
        // behaves consistently.
        _settings.Current.Integration.Mode = Mode;

        IsRunning = true;
        ResultText = null;
        LogText = string.Empty;
        PendingHostKey = null;
        SummaryText = null;
        PendingInboundChoices = null;
        foreach (var step in Steps)
        {
            step.Status = StageStatus.NotRun;
            step.Message = null;
        }

        _cts = new CancellationTokenSource();

        AppendLog("شروع راه‌اندازی (" + ModeText + ")… " + DateTime.Now.ToString("u"));

        try
        {
            var progress = new Progress<object>(OnStageProgress);
            if (IsIntegrationMode)
            {
                var result = await Task.Run(
                    () => _integration.DeployAsync(_settings.Current, ToIntegrationProgress(progress), _cts.Token),
                    CancellationToken.None).ConfigureAwait(true);

                ApplyIntegrationResult(result);
            }
            else
            {
                var result = await Task.Run(
                    () => _orchestrator.DeployAsync(_settings.Current, ToProgress(progress), _cts.Token),
                    CancellationToken.None).ConfigureAwait(true);

                ApplyDedicatedResult(result);
            }
        }
        catch (Exception ex)
        {
            ResultIsSuccess = false;
            ResultText = ex.Message;
            AppendLog("خطای غیرمنتظره: " + ex.Message);
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
            OnPropertyChanged(nameof(CanRun));
        }
    }

    private static IProgress<StageProgress> ToProgress(IProgress<object> any)
        => new SyncedProgress(any);

    private static IProgress<IntegrationProgress> ToIntegrationProgress(IProgress<object> any)
        => new SyncedIntegrationProgress(any);

    private sealed class SyncedProgress(IProgress<object> inner) : IProgress<StageProgress>
    {
        public void Report(StageProgress value) => inner.Report(value);
    }

    private sealed class SyncedIntegrationProgress(IProgress<object> inner) : IProgress<IntegrationProgress>
    {
        public void Report(IntegrationProgress value) => inner.Report(value);
    }

    private void OnStageProgress(object progress)
    {
        switch (progress)
        {
            case StageProgress classic:
                ApplyStepProgress(classic.Title, classic.Phase, classic.Message);
                break;
            case IntegrationProgress integration:
                ApplyStepProgress(integration.Title, integration.Phase, integration.Message);
                break;
        }
    }

    private void ApplyStepProgress(string title, StagePhase phase, string? message)
    {
        var step = Steps.FirstOrDefault(s => s.Title == title);
        if (step is null)
        {
            return;
        }

        step.Status = phase switch
        {
            StagePhase.Started => StageStatus.Running,
            StagePhase.Completed => StageStatus.Success,
            StagePhase.Failed => StageStatus.Failed,
            StagePhase.UserInput => StageStatus.AwaitingUser,
            _ => step.Status,
        };
        if (!string.IsNullOrEmpty(message))
        {
            step.Message = message;
        }

        CurrentStep = step;
        AppendLog((phase == StagePhase.Failed ? "[خطا] " : string.Empty)
            + step.Title
            + (string.IsNullOrEmpty(message) ? string.Empty : " — " + message));
    }

    private void ApplyDedicatedResult(DeploymentResult result)
    {
        ResultIsSuccess = result.Success;
        ResultText = result.Success
            ? "راه‌اندازی کامل و موفق بود؛ ارتباط برقرار است."
            : "راه‌اندازی ناموفق بود: " + result.Error
              + (result.RollbackPerformed ? Environment.NewLine + "بازگردانی انجام شد. " : string.Empty)
              + (result.ErrorDetail is null ? string.Empty : Environment.NewLine + result.ErrorDetail);
        AppendLog(result.Success ? "پایان موفق." : "پایان ناموفق: " + result.Error);
    }

    private void ApplyIntegrationResult(IntegrationDeploymentResult result)
    {
        ResultIsSuccess = result.Success;
        ResultText = result.Success
            ? "یکپارچه‌سازی کامل و موفق بود؛ دسترسی داخلی از مسیر سنایی کار می‌کند."
            : "یکپارچه‌سازی ناموفق بود: " + result.Error
              + (result.RollbackPerformed ? Environment.NewLine + "بازگردانی انجام شد: " + result.RollbackReport : string.Empty)
              + (result.ErrorDetail is null ? string.Empty : Environment.NewLine + result.ErrorDetail);
        AppendLog(result.Success ? "پایان موفق." : "پایان ناموفق: " + result.Error);
    }

    [RelayCommand]
    private void Cancel()
    {
        if (IsRunning)
        {
            AppendLog("درخواست لغو ثبت شد…");
            _cts?.Cancel();
        }
    }

    [RelayCommand]
    private void AcceptHostKey()
    {
        var tcs = _hostKeyTcs;
        _hostKeyTcs = null;
        PendingHostKey = null;
        tcs?.SetResult(HostKeyDecision.AcceptAndStore);
    }

    [RelayCommand]
    private void RejectHostKey()
    {
        var tcs = _hostKeyTcs;
        _hostKeyTcs = null;
        PendingHostKey = null;
        tcs?.SetResult(HostKeyDecision.Reject);
    }

    [RelayCommand]
    private void AcceptSummary()
    {
        var tcs = _summaryTcs;
        _summaryTcs = null;
        SummaryText = null;
        tcs?.SetResult(true);
    }

    [RelayCommand]
    private void RejectSummary()
    {
        var tcs = _summaryTcs;
        _summaryTcs = null;
        SummaryText = null;
        tcs?.SetResult(false);
    }

    [RelayCommand]
    private void ChooseInbound(string tag)
    {
        var tcs = _inboundTcs;
        _inboundTcs = null;
        PendingInboundChoices = null;
        tcs?.SetResult(tag);
    }

    [RelayCommand]
    private void CancelInboundChoice()
    {
        var tcs = _inboundTcs;
        _inboundTcs = null;
        PendingInboundChoices = null;
        tcs?.SetResult(null);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        UiNavigator.Navigate("Settings");
    }

    private TaskCompletionSource<HostKeyDecision>? _hostKeyTcs;
    private TaskCompletionSource<bool>? _summaryTcs;

    private void OnHostKeyDecisionRequested(HostKeyFingerprintInfo info, TaskCompletionSource<HostKeyDecision> tcs)
    {
        _hostKeyTcs = tcs;
        PendingHostKey = info;
        AppendLog("کلید میزبان ناشناخته است — در انتظار تأیید شما.");
    }

    private void OnSummaryApprovalRequested(DeploymentSummary summary, TaskCompletionSource<bool> tcs)
    {
        _summaryTcs = tcs;
        SummaryText = BuildSummaryText(summary);
        SummaryPortalConfig = summary.PortalConfigJson;
        SummaryBridgeConfig = summary.BridgeConfigJson;
        AppendLog("خلاصه تنظیمات نمایش داده شد — در انتظار تأیید شما.");
    }

    private void OnInboundSelectionRequested(IReadOnlyList<SanaeiInboundInfo> inbounds, string? currentTag, TaskCompletionSource<string?> tcs)
    {
        _inboundTcs = tcs;
        PendingInboundChoices = inbounds;
        AppendLog("Inboundهای پنل شناسایی شدند — انتخاب کنید کدام را کاربران فعلی استفاده می‌کنند.");
    }

    private string BuildSummaryText(DeploymentSummary summary)
    {
        var s = summary.Settings;
        return $"""
               VPS: {s.Vps.Host} (SSH {s.Vps.SshPort} — کاربر {s.Vps.SshUsername})
               حالت: {ModeText}
               Portal عمومی: {s.Vps.PortalPort} — Tunnel لوکال: {s.Vps.LocalTunnelPort}
               گواهی TLS: {s.Vps.TlsCertificatePath}
               مقصد سرویس داخلی: {s.Bridge.TargetHost}:{s.Bridge.TargetPort}
               دامنه: {(string.IsNullOrWhiteSpace(s.Integration.Domain) ? "—" : s.Integration.Domain)}
               Inbound انتخابی: {(string.IsNullOrWhiteSpace(s.Integration.SelectedInboundTag) ? "—" : s.Integration.SelectedInboundTag)}
               UUID: {summary.ProfileUuid}
               مسیر Xray ویندوز: {s.Bridge.V2RayNXrayPath}
               """;
    }

    private void AppendLog(string line)
    {
        LogText += line + Environment.NewLine;
    }
}
