using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.App.ViewModels;

/// <summary>One report row.</summary>
public partial class ReportRowViewModel : ObservableObject
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required DateTime StartedAtUtc { get; init; }

    public required ReportStatus Status { get; init; }

    public string Display =>
        $"{StartedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm} — {Title} — {StatusText}";

    public string StatusText => Status switch
    {
        ReportStatus.Success => "موفق",
        ReportStatus.Failed => "ناموفق",
        ReportStatus.Partial => "ناقص",
        _ => "در حال اجرا",
    };
}

/// <summary>Reports page: history, detail view, TXT/JSON export.</summary>
public partial class ReportsViewModel : ViewModelBase
{
    private readonly IReportService _reports;

    public ObservableCollection<ReportRowViewModel> Reports { get; } = new();

    [ObservableProperty]
    private ReportRowViewModel? _selectedReport;

    [ObservableProperty]
    private string? _detailText;

    [ObservableProperty]
    private string? _bannerText;

    public ReportsViewModel(IReportService reports)
    {
        _reports = reports;
    }

    [RelayCommand]
    public async Task ReloadAsync()
    {
        await RunBusyAsync("بارگذاری گزارش‌ها…", async _ =>
        {
            Reports.ReplaceAll(_reports.LoadReports()
                .Select(r => new ReportRowViewModel
                {
                    Id = r.Id,
                    Title = r.Title,
                    StartedAtUtc = r.StartedAtUtc,
                    Status = r.Status,
                }));
            SelectedReport = Reports.FirstOrDefault();
        });
    }

    partial void OnSelectedReportChanged(ReportRowViewModel? value)
    {
        if (value is null)
        {
            DetailText = null;
            return;
        }

        var report = _reports.LoadReports(500).FirstOrDefault(r => r.Id == value.Id);
        DetailText = report is null
            ? null
            : RenderReport(report);
    }

    [RelayCommand]
    private async Task ExportTxtAsync()
    {
        await ExportAsync(ReportExportFormat.Txt, "متن گزارش (*.txt)|*.txt", "txt");
    }

    [RelayCommand]
    private async Task ExportJsonAsync()
    {
        await ExportAsync(ReportExportFormat.Json, "گزارش JSON (*.json)|*.json", "json");
    }

    private async Task ExportAsync(ReportExportFormat format, string filter, string extension)
    {
        if (SelectedReport is null)
        {
            BannerText = "ابتدا یک گزارش را انتخاب کنید.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = filter,
            FileName = "OfficeBridge-Report-" + SelectedReport.Id[..8] + "." + extension,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        await RunBusyAsync("خروجی گزارش…", async ct =>
        {
            var path = await _reports.ExportReportAsync(SelectedReport.Id, format, dialog.FileName, ct);
            BannerText = "گزارش در مسیر زیر ذخیره شد:" + Environment.NewLine + path;
        });
    }

    private static string RenderReport(OperationReport report)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("عنوان: " + report.Title);
        sb.AppendLine("زمان شروع: " + report.StartedAtUtc.ToLocalTime());
        sb.AppendLine("وضعیت: " + (report.Status == ReportStatus.Success ? "موفق" : "ناموفق"));
        sb.AppendLine();
        foreach (var step in report.Steps)
        {
            sb.Append(step.Success ? "[OK] " : "[خطا] ").AppendLine(step.Title);
            if (!string.IsNullOrWhiteSpace(step.Detail))
            {
                sb.AppendLine("        " + step.Detail);
            }

            if (!string.IsNullOrWhiteSpace(step.Error))
            {
                sb.AppendLine("        خطا: " + step.Error);
            }
        }

        if (!string.IsNullOrWhiteSpace(report.Error))
        {
            sb.AppendLine().AppendLine("خطای کلی: " + report.Error);
        }

        return sb.ToString();
    }
}
