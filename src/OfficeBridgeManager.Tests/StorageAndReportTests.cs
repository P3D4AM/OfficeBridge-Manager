using Xunit;
using System.Text.Json;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Infrastructure.Reporting;
using OfficeBridgeManager.Infrastructure.Storage;

namespace OfficeBridgeManager.Tests;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly TestPathProvider _paths;
    private readonly SettingsService _service;

    public SettingsServiceTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-settings-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
        _service = new SettingsService(_paths);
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
    public async Task Settings_RoundTrip_PreservesValues()
    {
        var settings = _service.Current;
        settings.Vps.Host = "10.20.30.40";
        settings.Vps.PortalPort = 3443;
        settings.Bridge.CrmPort = 8080;
        settings.AcceptedHostFingerprintSha256 = "fp-value";

        await _service.SaveAsync(settings, CancellationToken.None);

        var reloaded = new SettingsService(_paths);
        Assert.Equal("10.20.30.40", reloaded.Current.Vps.Host);
        Assert.Equal(3443, reloaded.Current.Vps.PortalPort);
        Assert.Equal(8080, reloaded.Current.Bridge.CrmPort);
        Assert.Equal("fp-value", reloaded.Current.AcceptedHostFingerprintSha256);
    }

    [Fact]
    public async Task SettingsFile_ContainsNoSecretPlaceholders()
    {
        await _service.SaveAsync(_service.Current, CancellationToken.None);

        var json = await File.ReadAllTextAsync(_paths.SettingsFilePath);
        // Secrets live in the DPAPI-protected store, never in settings.json.
        // The enum value "authMode": "password" is a mode NAME, not a secret —
        // assert on the keys that would hold actual secrets instead.
        Assert.DoesNotContain("sshPassword", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("keyPassphrase", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ssh-key-passphrase", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CorruptSettingsFile_FallsBackToDefaults()
    {
        File.WriteAllText(_paths.SettingsFilePath, "{ not json at all");

        var service = new SettingsService(_paths);
        Assert.Equal(WellKnown.DefaultVpsHost, service.Current.Vps.Host);
    }
}

public sealed class ReportServiceTests : IDisposable
{
    private readonly TestPathProvider _paths;
    private readonly ReportService _service;

    public ReportServiceTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-reports-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
        _service = new ReportService(_paths);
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
    public void RecordAndLoad_PersistsEveryStepWithDurations()
    {
        var report = new OperationReport
        {
            Title = "راه‌اندازی آزمایشی",
            StartedAtUtc = DateTime.UtcNow,
        };
        report.Steps.Add(new ReportStep { Title = "مرحله ۱", Success = true, DurationMs = 12, Detail = "ok" });
        report.Steps.Add(new ReportStep { Title = "مرحله ۲", Success = false, DurationMs = 8, Error = "خطا" });
        report.Status = ReportStatus.Failed;
        report.FinishedAtUtc = DateTime.UtcNow;

        _service.Record(report);

        var loaded = _service.LoadReports(10);
        var single = Assert.Single(loaded);
        Assert.Equal(report.Id, single.Id);
        Assert.Equal(2, single.Steps.Count);
        Assert.Equal(12, single.Steps[0].DurationMs);
        Assert.Equal("خطا", single.Steps[1].Error);
    }

    [Fact]
    public async Task ExportTxt_RendersPersianReadableReport()
    {
        var report = new OperationReport
        {
            Title = "گزارش تست",
            StartedAtUtc = DateTime.UtcNow,
            Status = ReportStatus.Success,
            FinishedAtUtc = DateTime.UtcNow,
        };
        report.Steps.Add(new ReportStep { Title = "اتصال SSH", Success = true, DurationMs = 5, Detail = "متصل شد" });
        _service.Record(report);

        var destination = Path.Combine(_paths.TempDir, "export.txt");
        var path = await _service.ExportReportAsync(report.Id, ReportExportFormat.Txt, destination, CancellationToken.None);

        Assert.True(File.Exists(path));
        var content = await File.ReadAllTextAsync(path);
        Assert.Contains("OK", content);
        Assert.Contains("اتصال SSH", content);
    }

    [Fact]
    public async Task ExportJson_ProducesValidJson()
    {
        var report = new OperationReport
        {
            Title = "گزارش تست",
            StartedAtUtc = DateTime.UtcNow,
            Status = ReportStatus.Success,
            FinishedAtUtc = DateTime.UtcNow,
        };
        _service.Record(report);

        var destination = Path.Combine(_paths.TempDir, "export.json");
        await _service.ExportReportAsync(report.Id, ReportExportFormat.Json, destination, CancellationToken.None);

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(destination));
        Assert.Equal("گزارش تست", document.RootElement.GetProperty("title").GetString());
    }
}

public sealed class BackupServiceTests : IDisposable
{
    private readonly TestPathProvider _paths;
    private readonly FakeSshService _ssh;
    private readonly SettingsService _settings;
    private readonly Core.Logic.XrayConfigService _configs;
    private readonly Infrastructure.Remote.VpsDeploymentService _vps;
    private readonly BackupService _service;

    public BackupServiceTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-backups-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
        _ssh = new FakeSshService { Connected = true };
        _settings = new SettingsService(_paths);
        _configs = new Core.Logic.XrayConfigService(_paths);
        _vps = new Infrastructure.Remote.VpsDeploymentService(_ssh, _configs, _settings, _paths);
        _service = new BackupService(_paths, _ssh, _vps, new FakeBridgeDeploymentService(_paths), _settings, _configs);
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
    public async Task CreateBackup_CapturesRemoteAndLocalState()
    {
        _ssh.RemoteFiles[WellKnown.RemotePortalConfigPath] = "{ \"remote\": true }";
        _ssh.RemoteFiles[WellKnown.RemotePortalUnitPath] = "[Unit]\nDescription=x";
        Directory.CreateDirectory(_paths.ProgramDataDir);
        File.WriteAllText(_paths.BridgeConfigPath, "{ \"bridge\": true }");

        var entry = await _service.CreateBackupAsync("تست", CancellationToken.None);

        Assert.NotNull(entry);
        Assert.Equal(3, entry.Files.Count);
        Assert.True(File.Exists(Path.Combine(_paths.BackupsDir, entry.Id, "portal.json")));
    }

    [Fact]
    public async Task CreateBackup_OnEmptyDeployment_ReturnsNull()
    {
        var entry = await _service.CreateBackupAsync("تست", CancellationToken.None);
        Assert.Null(entry);
    }

    [Fact]
    public async Task RestoreBackup_RestoresPortalConfigAndLocalConfig()
    {
        // Deploy a "previous" state, back it up, then change it.
        var settings = _settings.Current;
        var oldConfig = _configs.GeneratePortalConfig(settings, Guid.NewGuid());
        _ssh.RemoteFiles[WellKnown.RemotePortalConfigPath] = oldConfig;
        File.WriteAllText(_paths.BridgeConfigPath, "{ \"bridge\": true }");

        var entry = await _service.CreateBackupAsync("اولیه", CancellationToken.None);
        Assert.NotNull(entry);

        // Break the current state.
        _ssh.RemoteFiles[WellKnown.RemotePortalConfigPath] = "{ \"broken\": true }";

        var outcome = await _service.RestoreBackupAsync(entry!.Id, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal(oldConfig, _ssh.RemoteFiles[WellKnown.RemotePortalConfigPath]);
        Assert.Equal("{ \"bridge\": true }", await File.ReadAllTextAsync(_paths.BridgeConfigPath));
    }

    [Fact]
    public async Task DeleteBackup_RemovesFolderAndEntry()
    {
        _ssh.RemoteFiles[WellKnown.RemotePortalConfigPath] = "{ \"remote\": true }";
        var entry = await _service.CreateBackupAsync("اولیه", CancellationToken.None);
        Assert.NotNull(entry);

        await _service.DeleteBackupAsync(entry!.Id, CancellationToken.None);

        Assert.Empty(await _service.ListBackupsAsync());
        Assert.False(Directory.Exists(Path.Combine(_paths.BackupsDir, entry.Id)));
    }
}
