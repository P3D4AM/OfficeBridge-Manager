using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;
using Serilog;

namespace OfficeBridgeManager.Infrastructure.Storage;

/// <summary>
/// Persists AppSettings as readable JSON (no secrets) with atomic writes.
/// Secrets live separately in the DPAPI-protected store.
///
/// Loading is deliberately resilient: missing, corrupt, empty, partial and
/// explicit-null files never crash the app and never wipe unrelated user
/// values. Every loaded snapshot is passed through <see cref="AppSettings.Normalize"/>.
/// Enums are read from both their numeric and their textual representation so
/// that hand-edited files (and files written by earlier versions) still parse.
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters =
        {
            // Enums were persisted as raw numbers by v0.1.0; accept numbers
            // AND names ("Light"/"dark"/...) from older or hand-edited files.
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true),
        },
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
                return Default();
            }

            var json = File.ReadAllText(_paths.SettingsFilePath);
            return Parse(json);
        }
        catch (JsonException ex)
        {
            // Corrupt settings must not brick the app — fall back to defaults.
            Log.Error(ex, "Settings file is corrupt and will be ignored (defaults used): {Path}", _paths.SettingsFilePath);
            return Default();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Settings file is unreadable and will be ignored (defaults used): {Path}", _paths.SettingsFilePath);
            return Default();
        }
    }

    private AppSettings Parse(string json)
    {
        // v0.1.0 files carry crmHost/crmPort under "bridge". Migrate them
        // transparently — once — keeping a verbatim backup of the original
        // file on disk so the operator can always revert to v0.1.0 settings.
        if (SettingsMigrator.NeedsMigration(json))
        {
            BackupLegacyFile();
            (json, _) = SettingsMigrator.Migrate(json);
            Log.Information("Legacy v0.1.0 settings keys migrated (crmHost→targetHost, crmPort→targetPort); original backed up: {Path}", LegacyBackupPath);
        }

        AppSettings? settings = TryDeserialize(json);

        if (settings is null)
        {
            // Old or hand-edited files may carry explicit nulls for non-nullable
            // members ("theme": null, "profileUuid": null, ...). Instead of
            // discarding every other value, strip the null members and retry —
            // the user's remaining settings are preserved.
            Log.Warning("Settings file failed strict parsing; retrying with null members stripped: {Path}", _paths.SettingsFilePath);
            settings = TryDeserialize(StripNullValues(json));
        }

        if (settings is null)
        {
            Log.Error("Settings file could not be parsed even without null members; defaults used: {Path}", _paths.SettingsFilePath);
            return Default();
        }

        settings.Normalize();
        return settings;
    }

    /// <summary>Verbatim copy of the pre-migration file (created once, never overwritten).</summary>
    private string LegacyBackupPath => _paths.SettingsFilePath + ".legacy-v0.1.bak";

    private void BackupLegacyFile()
    {
        try
        {
            if (File.Exists(_paths.SettingsFilePath) && !File.Exists(LegacyBackupPath))
            {
                File.Copy(_paths.SettingsFilePath, LegacyBackupPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Migration proceeds even when the backup copy fails — the values
            // themselves are never lost, only the revert-to-v0.1.0 convenience.
            Log.Warning(ex, "Could not create the legacy settings backup at {Path}", LegacyBackupPath);
        }
    }

    private static AppSettings? TryDeserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(json, Options);
        }
        catch (JsonException ex)
        {
            Log.Debug(ex, "Settings JSON parse failed");
            return null;
        }
    }

    private static AppSettings Default()
    {
        var settings = new AppSettings();
        settings.Normalize();
        return settings;
    }

    /// <summary>Returns a copy of the JSON with every null-valued member removed.</summary>
    private static string StripNullValues(string json)
    {
        using var document = JsonDocument.Parse(json);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteWithoutNulls(document.RootElement, writer);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteWithoutNulls(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.Null)
                    {
                        continue;
                    }

                    writer.WritePropertyName(property.Name);
                    WriteWithoutNulls(property.Value, writer);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteWithoutNulls(item, writer);
                }

                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }
}
