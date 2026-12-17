using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;
using Serilog;

namespace OfficeBridgeManager.Infrastructure.Windows;

/// <summary>
/// Windows Task Scheduler bridge task ("OfficeBridge"): registered via XML
/// (boot trigger, SYSTEM principal, restart-on-failure) using schtasks.
/// </summary>
public sealed class TaskSchedulerService : ITaskSchedulerService
{
    private readonly IPathProvider _paths;

    public TaskSchedulerService(IPathProvider paths)
    {
        _paths = paths;
    }

    public async Task<bool> IsTaskRegisteredAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var result = await RunSchtasksAsync("/Query /TN " + Quote(WellKnown.BridgeTaskName), ct).ConfigureAwait(false);
        return result.ExitCode == 0;
    }

    public async Task<bool> EnsureBridgeTaskAsync(string taskXml, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Task Scheduler فقط روی ویندوز در دسترس است.");
        }

        _paths.EnsureDirectories();

        // schtasks expects UTF-16 XML.
        await File.WriteAllTextAsync(_paths.BridgeTaskXmlPath, taskXml, Encoding.Unicode, ct).ConfigureAwait(false);

        var result = await RunSchtasksAsync(
            $"/Create /F /TN {Quote(WellKnown.BridgeTaskName)} /XML {Quote(_paths.BridgeTaskXmlPath)}",
            ct).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            Log.Error("Task registration failed: {Output}", (result.Output + result.Error).Trim());
            return false;
        }

        Log.Information("Scheduled task {Task} registered", WellKnown.BridgeTaskName);
        return true;
    }

    public async Task<bool> DeleteTaskAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var result = await RunSchtasksAsync(
            $"/Delete /F /TN {Quote(WellKnown.BridgeTaskName)}", ct).ConfigureAwait(false);
        return result.ExitCode == 0
            || (result.Output + result.Error).Contains("cannot find", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> ChangeTaskStateAsync(bool enabled, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var flag = enabled ? "/ENABLE" : "/DISABLE";
        var result = await RunSchtasksAsync(
            $"/Change /TN {Quote(WellKnown.BridgeTaskName)} {flag}", ct).ConfigureAwait(false);
        return result.ExitCode == 0;
    }

    public async Task<string> GetTaskInfoAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !await IsTaskRegisteredAsync(ct).ConfigureAwait(false))
        {
            return "Task ثبت نشده است.";
        }

        const string script = """
            $task = Get-ScheduledTask -TaskName 'OfficeBridge' -ErrorAction SilentlyContinue
            if ($null -eq $task) { 'MISSING' } else {
              $info = $task | Get-ScheduledTaskInfo
              [PSCustomObject]@{
                state = [string]$task.State
                lastRun = [string]$info.LastRunTime
                lastResult = [int]$info.LastTaskResult
                nextRun = [string]$info.NextRunTime
                missed = [int]$info.NumberOfMissedRuns
              } | ConvertTo-Json -Compress
            }
            """;

        var output = await WindowsBridgeController.RunPowerShellForScriptAsync(script, ct).ConfigureAwait(false);
        return FormatTaskInfo(output);
    }

    internal static string FormatTaskInfo(string output)
    {
        try
        {
            var node = JsonNode.Parse(output.Trim());
            if (node is JsonObject o)
            {
                var state = o["state"]?.ToString();
                var lastRun = o["lastRun"]?.ToString();
                var lastResult = o["lastResult"]?.ToString();
                var nextRun = o["nextRun"]?.ToString();
                var missed = o["missed"]?.ToString();
                return $"وضعیت Task: {state} — آخرین اجرا: {lastRun} — نتیجه آخرین اجرا: {lastResult} — اجرای بعدی: {nextRun} — تاخیرها: {missed}";
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            // Fall through to raw output.
        }

        return output.Trim();
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunSchtasksAsync(string arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(start);
        if (process is null)
        {
            return (-1, string.Empty, "schtasks could not start");
        }

        var output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var error = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return (process.ExitCode, output, error);
    }

    private static string Quote(string value) => "\"" + value + "\"";
}
