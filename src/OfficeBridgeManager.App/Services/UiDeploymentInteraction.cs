using System.Windows;
using System.Windows.Threading;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.App.Services;

/// <summary>
/// Bridges deployment-time user interactions (host key confirmation, final
/// summary) into the wizard UI using TaskCompletionSource — the SSH worker
/// thread blocks until the user decides, the UI never blocks.
/// </summary>
public sealed class UiDeploymentInteraction : IDeploymentInteraction
{
    private readonly Dispatcher _dispatcher;

    public UiDeploymentInteraction()
    {
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    /// <summary>Raised (on the UI thread) when the host-key decision is required.</summary>
    public event Action<HostKeyFingerprintInfo, TaskCompletionSource<HostKeyDecision>>? HostKeyDecisionRequested;

    /// <summary>Raised (on the UI thread) when the deployment summary must be approved.</summary>
    public event Action<DeploymentSummary, TaskCompletionSource<bool>>? SummaryApprovalRequested;

    public Task<HostKeyDecision> ConfirmHostKeyAsync(HostKeyFingerprintInfo fingerprint, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<HostKeyDecision>();
        _dispatcher.BeginInvoke(() => HostKeyDecisionRequested?.Invoke(fingerprint, tcs));
        return tcs.Task;
    }

    public Task<bool> ConfirmDeploymentAsync(DeploymentSummary summary, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>();
        _dispatcher.BeginInvoke(() => SummaryApprovalRequested?.Invoke(summary, tcs));
        return tcs.Task;
    }
}

/// <summary>Application-wide navigation requests (page keys).</summary>
public static class UiNavigator
{
    public static event Action<string>? NavigateRequested;

    public static void Navigate(string pageKey) => NavigateRequested?.Invoke(pageKey);
}
