using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.App.ViewModels;

/// <summary>One diagnostic row.</summary>
public partial class DiagnosticRowViewModel : ObservableObject
{
    [ObservableProperty]
    private CheckStatus _status = CheckStatus.NotRun;

    [ObservableProperty]
    private string? _detail;

    [ObservableProperty]
    private string? _hint;

    [ObservableProperty]
    private string? _durationText;

    [ObservableProperty]
    private bool _isExpanded;

    public required DiagnosticId Id { get; init; }

    public required string Title { get; init; }

    public string StatusText => Status switch
    {
        CheckStatus.Passed => "تایید شد",
        CheckStatus.Warning => "هشدار",
        CheckStatus.Failed => "خطا",
        CheckStatus.Running => "در حال اجرا",
        CheckStatus.Skipped => "رد شد",
        _ => "بررسی نشده",
    };
}

/// <summary>Troubleshooting page: 17 checks with cause + fix.</summary>
public partial class DiagnosticsViewModel : ViewModelBase
{
    private readonly IDiagnosticsService _diagnostics;
    private readonly ISystemProbe _system;

    public ObservableCollection<DiagnosticRowViewModel> Rows { get; } = new();

    [ObservableProperty]
    private string? _bannerText;

    public DiagnosticsViewModel(IDiagnosticsService diagnostics, ISystemProbe system)
    {
        _diagnostics = diagnostics;
        _system = system;
    }

    [RelayCommand]
    private async Task RunAllAsync()
    {
        await RunBusyAsync("اجرای تمام آزمون‌ها…", async ct =>
        {
            BannerText = null;
            Rows.Clear();
            var results = await _diagnostics.RunAllAsync(null, ct);
            foreach (var result in results)
            {
                Rows.Add(new DiagnosticRowViewModel
                {
                    Id = result.Id,
                    Title = result.Title,
                    Status = result.Status,
                    Detail = result.Detail,
                    Hint = result.Hint,
                    DurationText = result.DurationMs + " م‌ث",
                });
            }

            var failed = results.Count(r => r.Status == CheckStatus.Failed);
            BannerText = failed == 0
                ? "همه آزمون‌ها موفق بودند."
                : $"{failed} آزمون ناموفق — راه‌حل پیشنهادی هر ردیف را ببینید.";
        });
    }

    [RelayCommand]
    private async Task RunOneAsync(DiagnosticRowViewModel row)
    {
        if (IsBusy)
        {
            return;
        }

        await RunBusyAsync("اجرای آزمون…", async ct =>
        {
            row.Status = CheckStatus.Running;
            var result = await _diagnostics.RunAsync(row.Id, ct);
            row.Status = result.Status;
            row.Detail = result.Detail;
            row.Hint = result.Hint;
            row.DurationText = result.DurationMs + " م‌ث";
        });
    }
}
