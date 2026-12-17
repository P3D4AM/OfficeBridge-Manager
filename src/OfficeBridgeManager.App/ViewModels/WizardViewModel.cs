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

/// <summary>One row of the wizard step list.</summary>
public partial class WizardStepViewModel : ObservableObject
{
    [ObservableProperty]
    private StageStatus _status = StageStatus.NotRun;

    [ObservableProperty]
    private string? _message;

    public required DeploymentStageId Id { get; init; }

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
/// The 18-step first-run wizard. All heavy work runs in the background;
/// user interactions (host key / final summary) surface as in-page panels.
/// </summary>
public partial class WizardViewModel : ViewModelBase
{
    private readonly DeploymentOrchestrator _orchestrator;
    private readonly ISettingsService _settings;
    private readonly UiDeploymentInteraction _interaction;
    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;
    private CancellationTokenSource? _cts;

    public ObservableCollection<WizardStepViewModel> Steps { get; } = new(
        DeploymentStageCatalog.All.Select(s => new WizardStepViewModel
        {
            Id = s.Id,
            Title = s.Title,
            Description = s.Description,
        }));

    [ObservableProperty]
    private string _logText = string.Empty;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private WizardStepViewModel? _currentStep;

    [ObservableProperty]
    private DeploymentResult? _lastResult;

    [ObservableProperty]
    private HostKeyFingerprintInfo? _pendingHostKey;

    [ObservableProperty]
    private string? _summaryText;

    [ObservableProperty]
    private string? _summaryPortalConfig;

    [ObservableProperty]
    private string? _summaryBridgeConfig;

    [ObservableProperty]
    private bool _resultIsSuccess;

    [ObservableProperty]
    private string? _resultText;

    public bool CanRun => !IsRunning;

    public WizardViewModel(
        DeploymentOrchestrator orchestrator,
        ISettingsService settings,
        UiDeploymentInteraction interaction)
    {
        _orchestrator = orchestrator;
        _settings = settings;
        _interaction = interaction;

        _interaction.HostKeyDecisionRequested += OnHostKeyDecisionRequested;
        _interaction.SummaryApprovalRequested += OnSummaryApprovalRequested;
    }

    [RelayCommand]
    private async Task RunAsync()
    {
        if (IsRunning)
        {
            return;
        }

        IsRunning = true;
        LastResult = null;
        ResultText = null;
        LogText = string.Empty;
        PendingHostKey = null;
        SummaryText = null;
        foreach (var step in Steps)
        {
            step.Status = StageStatus.NotRun;
            step.Message = null;
        }

        _cts = new CancellationTokenSource();

        AppendLog("شروع راه‌اندازی… " + DateTime.Now.ToString("u"));

        try
        {
            var progress = new Progress<StageProgress>(OnStageProgress);
            var result = await Task.Run(
                () => _orchestrator.DeployAsync(_settings.Current, progress, _cts.Token),
                CancellationToken.None);

            LastResult = result;
            ResultIsSuccess = result.Success;
            ResultText = result.Success
                ? "راه‌اندازی کامل و موفق بود؛ ارتباط برقرار است."
                : "راه‌اندازی ناموفق بود: " + result.Error
                  + (result.RollbackPerformed
                      ? Environment.NewLine + "بازگردانی انجام شد. "
                      : string.Empty)
                  + (result.ErrorDetail is null ? string.Empty : Environment.NewLine + result.ErrorDetail);

            AppendLog(result.Success
                ? "پایان موفق."
                : "پایان ناموفق: " + result.Error);
        }
        catch (Exception ex)
        {
            LastResult = null;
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

    private static string BuildSummaryText(DeploymentSummary summary)
    {
        var s = summary.Settings;
        return $"""
               VPS: {s.Vps.Host} (SSH {s.Vps.SshPort} — کاربر {s.Vps.SshUsername})
               Portal عمومی: {s.Vps.PortalPort} — Tunnel لوکال: {s.Vps.LocalTunnelPort}
               گواهی TLS: {s.Vps.TlsCertificatePath}
               مقصد CRM: {s.Bridge.CrmHost}:{s.Bridge.CrmPort}
               UUID: {summary.ProfileUuid}
               مسیر Xray ویندوز: {s.Bridge.V2RayNXrayPath}
               """;
    }

    private void OnStageProgress(StageProgress progress)
    {
        var step = Steps.FirstOrDefault(s => s.Id == progress.Stage);
        if (step is null)
        {
            return;
        }

        step.Status = progress.Phase switch
        {
            StagePhase.Started => StageStatus.Running,
            StagePhase.Completed => StageStatus.Success,
            StagePhase.Failed => StageStatus.Failed,
            StagePhase.UserInput => StageStatus.AwaitingUser,
            _ => step.Status,
        };
        if (!string.IsNullOrEmpty(progress.Message))
        {
            step.Message = progress.Message;
        }

        CurrentStep = step;
        AppendLog((progress.Phase == StagePhase.Failed ? "[خطا] " : string.Empty)
            + step.Title
            + (string.IsNullOrEmpty(progress.Message) ? string.Empty : " — " + progress.Message));
    }

    private void AppendLog(string line)
    {
        LogText += line + Environment.NewLine;
    }
}
