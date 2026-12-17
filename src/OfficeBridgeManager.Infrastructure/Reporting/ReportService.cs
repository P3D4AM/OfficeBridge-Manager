using System.Globalization;
using System.Text;
using System.Text.Json;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;
using Serilog;

namespace OfficeBridgeManager.Infrastructure.Reporting;

/// <summary>
/// Operation reports are persisted one JSON file per operation and can be
/// exported to human-readable TXT or pretty JSON.
/// </summary>
public sealed class ReportService : IReportService
{
    private const int MaxStoredReports = 200;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _reportsDir;

    public ReportService(IPathProvider paths)
    {
        _reportsDir = paths.ReportsDir;
    }

    public void Record(OperationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        try
        {
            Directory.CreateDirectory(_reportsDir);
            var path = Path.Combine(_reportsDir, report.Id + ".json");
            File.WriteAllText(path, JsonSerializer.Serialize(report, Options));
            Prune();
        }
        catch (IOException ex)
        {
            Log.Warning(ex, "Failed to persist operation report {Id}", report.Id);
        }
    }

    public IReadOnlyList<OperationReport> LoadReports(int limit = 100)
    {
        if (!Directory.Exists(_reportsDir))
        {
            return Array.Empty<OperationReport>();
        }

        var reports = new List<OperationReport>();
        foreach (var file in Directory.EnumerateFiles(_reportsDir, "*.json"))
        {
            try
            {
                var report = JsonSerializer.Deserialize<OperationReport>(File.ReadAllText(file), Options);
                if (report is not null)
                {
                    reports.Add(report);
                }
            }
            catch (JsonException)
            {
                // Skip corrupt files.
            }
        }

        return reports.OrderByDescending(r => r.StartedAtUtc).Take(Math.Clamp(limit, 1, MaxStoredReports)).ToList();
    }

    public async Task<string> ExportReportAsync(string reportId, ReportExportFormat format, string destinationPath, CancellationToken ct)
    {
        var path = Path.Combine(_reportsDir, reportId + ".json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("گزارش درخواستی یافت نشد: " + reportId);
        }

        var report = JsonSerializer.Deserialize<OperationReport>(File.ReadAllText(path), Options)
            ?? throw new InvalidOperationException("گزارش قابل خواندن نیست.");

        var content = format == ReportExportFormat.Json
            ? JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true })
            : RenderTxt(report);

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await File.WriteAllTextAsync(destinationPath, content, Encoding.UTF8, ct).ConfigureAwait(false);
        return destinationPath;
    }

    private static string RenderTxt(OperationReport report)
    {
        var fa = CultureInfo.GetCultureInfo("fa-IR");
        var sb = new StringBuilder();
        sb.AppendLine(WellKnown.ProductName + " — گزارش عملیات");
        sb.AppendLine("عنوان: " + report.Title);
        sb.AppendLine("شناسه: " + report.Id);
        sb.AppendLine("زمان شروع: " + report.StartedAtUtc.ToString("G", fa));
        sb.AppendLine("زمان پایان: " + (report.FinishedAtUtc?.ToString("G", fa) ?? "—"));
        sb.AppendLine("وضعیت: " + StatusText(report.Status));
        sb.AppendLine();

        sb.AppendLine("مراحل:");
        foreach (var step in report.Steps)
        {
            sb.Append('[').Append(step.Success ? "OK" : "FAIL").Append("] ")
                .Append(step.Title)
                .Append(" — ")
                .Append(step.DurationMs)
                .AppendLine(" میلی‌ثانیه");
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

        if (!string.IsNullOrWhiteSpace(report.EnvironmentSummary))
        {
            sb.AppendLine().AppendLine("محیط: " + report.EnvironmentSummary);
        }

        return sb.ToString();
    }

    private static string StatusText(ReportStatus status) => status switch
    {
        ReportStatus.Running => "در حال اجرا",
        ReportStatus.Success => "موفق",
        ReportStatus.Failed => "ناموفق",
        ReportStatus.Partial => "ناقص",
        _ => status.ToString(),
    };

    private void Prune()
    {
        try
        {
            var files = new DirectoryInfo(_reportsDir)
                .EnumerateFiles("*.json")
                .OrderByDescending(f => f.CreationTimeUtc)
                .Skip(MaxStoredReports)
                .ToList();
            foreach (var file in files)
            {
                file.Delete();
            }
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}
