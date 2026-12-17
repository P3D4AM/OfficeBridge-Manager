using System.Text.Json;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Infrastructure.Storage;

/// <summary>
/// Persists AppSettings as readable JSON (no secrets) with atomic writes.
/// Secrets live separately in the DPAPI-protected store.
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly IPathProvider _paths;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SettingsService(IPathProvider paths)
    {
        _paths = paths;
        Current = Load();
    }

    public AppSettings Current { get; private set; }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _paths.EnsureDirectories();
            var temp = _paths.SettingsFilePath + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(settings, Options), ct).ConfigureAwait(false);
            File.Move(temp, _paths.SettingsFilePath, overwrite: true);
            Current = settings;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReloadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Current = Load();
        }
        finally
        {
            _gate.Release();
        }
    }

    private AppSettings Load()
    {
        try
        {
            if (!File.Exists(_paths.SettingsFilePath))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(_paths.SettingsFilePath);
            return JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new AppSettings();
        }
        catch (JsonException)
        {
            // Corrupt settings must not brick the app — fall back to defaults.
            return new AppSettings();
        }
    }
}
