using System.Text.Json;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;
using Serilog;

namespace OfficeBridgeManager.Infrastructure.Storage;

/// <summary>
/// Real backup/restore: every deployment first captures the previous
/// portal.json, systemd unit and local bridge config; restores re-deploy
/// through the safe pipeline (never a raw file overwrite).
/// </summary>
public sealed class BackupService : IBackupService
{
    private const string PortalRole = "portal.json";
    private const string UnitRole = "xray-office-portal.service";
    private const string BridgeRole = "office-bridge.json";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly IPathProvider _paths;
    private readonly ISshService _ssh;
    private readonly IVpsDeploymentService _vps;
    private readonly IBridgeDeploymentService _bridge;
    private readonly ISettingsService _settings;
    private readonly IXrayConfigService _configs;

    public BackupService(
        IPathProvider paths,
        ISshService ssh,
        IVpsDeploymentService vps,
        IBridgeDeploymentService bridge,
        ISettingsService settings,
        IXrayConfigService configs)
    {
        _paths = paths;
        _ssh = ssh;
        _vps = vps;
        _bridge = bridge;
        _settings = settings;
        _configs = configs;
    }

    public async Task<BackupEntry?> CreateBackupAsync(string note, CancellationToken ct)
    {
        var id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
        var dir = Path.Combine(_paths.BackupsDir, id);
        Directory.CreateDirectory(dir);

        var files = new Dictionary<string, string>();
        var captured = new List<string>();

        // Remote side (requires an active SSH session).
        if (_ssh.IsConnected)
        {
            if (await _ssh.FileExistsAsync(WellKnown.RemotePortalConfigPath, ct).ConfigureAwait(false))
            {
                await _ssh.DownloadFileAsync(WellKnown.RemotePortalConfigPath, Path.Combine(dir, PortalRole), ct)
                    .ConfigureAwait(false);
                files[PortalRole] = PortalRole;
                captured.Add("کانفیگ Portal (VPS)");
            }

            if (await _ssh.FileExistsAsync(WellKnown.RemotePortalUnitPath, ct).ConfigureAwait(false))
            {
                await _ssh.DownloadFileAsync(WellKnown.RemotePortalUnitPath, Path.Combine(dir, UnitRole), ct)
                    .ConfigureAwait(false);
                files[UnitRole] = UnitRole;
                captured.Add("فایل سرویس systemd");
            }
        }

        // Local side.
        if (File.Exists(_paths.BridgeConfigPath))
        {
            File.Copy(_paths.BridgeConfigPath, Path.Combine(dir, BridgeRole), overwrite: true);
            files[BridgeRole] = BridgeRole;
            captured.Add("کانفیگ Bridge (ویندوز)");
        }

        if (files.Count == 0)
        {
            try
            {
                Directory.Delete(dir, false);
            }
            catch (IOException)
            {
                // Best effort.
            }

            return null;
        }

        var entry = new BackupEntry
        {
            Id = id,
            CreatedAtUtc = DateTime.UtcNow,
            ProfileUuid = _settings.Current.ProfileUuid,
            Files = files,
            Source = note,
            Note = note,
            CapturedSummary = string.Join("، ", captured),
        };

        await SaveManifestAsync(entry, ct).ConfigureAwait(false);
        Log.Information("Backup {Id} captured: {Parts}", id, entry.CapturedSummary);
        return entry;
    }

    public async Task<IReadOnlyList<BackupEntry>> ListBackupsAsync(CancellationToken ct = default)
    {
        var catalog = await ReadCatalogAsync(ct).ConfigureAwait(false);
        return catalog.Entries
            .OrderByDescending(e => e.CreatedAtUtc)
            .ToList();
    }

    public async Task<BackupEntry?> GetBackupAsync(string id, CancellationToken ct = default)
    {
        var catalog = await ReadCatalogAsync(ct).ConfigureAwait(false);
        return catalog.Entries.FirstOrDefault(e => e.Id == id);
    }

    public async Task<RollbackOutcome> RestoreBackupAsync(string backupId, CancellationToken ct)
    {
        var entry = await GetBackupAsync(backupId, ct).ConfigureAwait(false)
            ?? throw new FileNotFoundException("نسخه پشتیبان یافت نشد: " + backupId);

        var dir = Path.Combine(_paths.BackupsDir, entry.Id);
        var report = new List<string>
        {
            "بازیابی نسخه " + entry.Id + " (" + entry.CapturedSummary + ")",
        };

        // Safety backup of the current (possibly broken) state first.
        var pre = await CreateBackupAsync("خودکار — وضعیت پیش از بازیابی", ct).ConfigureAwait(false);
        if (pre is not null)
        {
            report.Add("نسخه ایمنی از وضعیت فعلی تهیه شد: " + pre.Id);
        }

        if (entry.Files.TryGetValue(PortalRole, out var portalFile))
        {
            var settings = _settings.Current;
            var ctx = new DeploymentContext
            {
                Settings = settings,
                PortalConfigJson = await File.ReadAllTextAsync(Path.Combine(dir, portalFile), ct).ConfigureAwait(false),
                PortalUnitContent = _configs.GeneratePortalSystemdUnit(settings),
                RestoreMode = true,
            };
            var portalResult = await _vps.InstallPortalAsync(ctx, ct).ConfigureAwait(false);
            report.Add(portalResult.Success
                ? "پورتال از نسخه پشتیبان بازگردانی و سرویس راه‌اندازی شد."
                : "بازگردانی پورتال ناموفق بود: " + portalResult.Error);
            if (!portalResult.Success)
            {
                return new RollbackOutcome(false, string.Join(Environment.NewLine, report));
            }
        }

        if (entry.Files.TryGetValue(BridgeRole, out var bridgeFile))
        {
            var wasRunning = _bridge.GetBridgeStatusAsync(ct).GetAwaiter().GetResult().State == ServiceState.Running;
            File.Copy(Path.Combine(dir, bridgeFile), _paths.BridgeConfigPath, overwrite: true);
            var control = await _bridge.ControlBridgeAsync(ServiceAction.Restart, ct).ConfigureAwait(false);
            report.Add(control.Success
                ? "کانفیگ Bridge بازگردانی و پردازش راه‌اندازی مجدد شد."
                : "بازگردانی Bridge ناموفق بود: " + control.Message);
            if (!control.Success)
            {
                return new RollbackOutcome(false, string.Join(Environment.NewLine, report));
            }
        }

        var outcome = new RollbackOutcome(true, string.Join(Environment.NewLine, report));
        Log.Information("Backup {Id} restored", backupId);
        return outcome;
    }

    public async Task DeleteBackupAsync(string id, CancellationToken ct)
    {
        var catalog = await ReadCatalogAsync(ct).ConfigureAwait(false);
        var entry = catalog.Entries.FirstOrDefault(e => e.Id == id)
            ?? throw new FileNotFoundException("نسخه پشتیبان یافت نشد: " + id);

        catalog.Entries.Remove(entry);
        await WriteCatalogAsync(catalog, ct).ConfigureAwait(false);

        var dir = Path.Combine(_paths.BackupsDir, entry.Id);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private async Task<BackupCatalog> ReadCatalogAsync(CancellationToken ct)
    {
        var path = Path.Combine(_paths.BackupsDir, "backups.json");
        if (!File.Exists(path))
        {
            return new BackupCatalog();
        }

        try
        {
            return JsonSerializer.Deserialize<BackupCatalog>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), Options)
                ?? new BackupCatalog();
        }
        catch (JsonException)
        {
            return new BackupCatalog();
        }
    }

    private async Task SaveManifestAsync(BackupEntry entry, CancellationToken ct)
    {
        var catalog = await ReadCatalogAsync(ct).ConfigureAwait(false);
        catalog.Entries.Add(entry);
        catalog.Entries = catalog.Entries
            .OrderByDescending(e => e.CreatedAtUtc)
            .Take(WellKnown.MaxRetainedBackups)
            .ToList();
        await WriteCatalogAsync(catalog, ct).ConfigureAwait(false);
        PruneFolders(catalog);
    }

    private async Task WriteCatalogAsync(BackupCatalog catalog, CancellationToken ct)
    {
        _paths.EnsureDirectories();
        var path = Path.Combine(_paths.BackupsDir, "backups.json");
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(catalog, Options), ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    private void PruneFolders(BackupCatalog catalog)
    {
        var keep = catalog.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        if (!Directory.Exists(_paths.BackupsDir))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(_paths.BackupsDir))
        {
            var name = Path.GetFileName(dir);
            if (!keep.Contains(name))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (IOException)
                {
                    // Best effort.
                }
            }
        }
    }
}
