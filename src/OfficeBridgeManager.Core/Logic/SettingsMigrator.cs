using System.Text.Json;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>
/// One-way, lossless migration of settings files written by v0.1.0 into the
/// v0.2.0 schema. Everything else in the file is preserved verbatim.
///
/// Renames applied (inside the <c>bridge</c> object only):
///   crmHost  →  targetHost
///   crmPort  →  targetPort
///
/// The CRM-centric model of v0.1.0 became the generic internal-service model.
/// The migration is idempotent (running it twice changes nothing) and never
/// discards unknown keys — future or hand-added values survive round-trips.
/// </summary>
public static class SettingsMigrator
{
    /// <summary>Legacy property names, mapped to their v0.2.0 counterparts.</summary>
    private static readonly (string Legacy, string Current)[] BridgeRenames =
    {
        ("crmHost", "targetHost"),
        ("crmPort", "targetPort"),
    };

    /// <summary>Returns true when the JSON still carries legacy keys.</summary>
    public static bool NeedsMigration(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("bridge", out var bridge)
                || bridge.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            foreach (var (legacy, _) in BridgeRenames)
            {
                if (HasProperty(bridge, legacy))
                {
                    return true;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Rewrites legacy keys to their v0.2.0 names. Returns the rewritten JSON
    /// and whether anything changed. Invalid JSON is returned unchanged.
    /// </summary>
    public static (string Json, bool Changed) Migrate(string json)
    {
        if (!NeedsMigration(json))
        {
            return (json, false);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                RewriteRoot(document.RootElement, writer);
            }

            return (System.Text.Encoding.UTF8.GetString(buffer.ToArray()), true);
        }
        catch (JsonException)
        {
            return (json, false);
        }
    }

    private static void RewriteRoot(JsonElement root, Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        foreach (var property in root.EnumerateObject())
        {
            writer.WritePropertyName(property.Name);
            if (string.Equals(property.Name, "bridge", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Object)
            {
                RewriteBridge(property.Value, writer);
            }
            else
            {
                property.Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void RewriteBridge(JsonElement bridge, Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        foreach (var property in bridge.EnumerateObject())
        {
            var renamed = CurrentNameOf(property.Name);
            if (renamed is null)
            {
                writer.WritePropertyName(property.Name);
                property.Value.WriteTo(writer);
                continue;
            }

            // A file carrying BOTH the legacy and the current name (hand-merged)
            // keeps the current value; the legacy copy is dropped so the JSON
            // stays free of duplicate keys.
            if (HasProperty(bridge, renamed))
            {
                continue;
            }

            writer.WritePropertyName(renamed);
            property.Value.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    /// <summary>The v0.2.0 name of a legacy property, or null when not a legacy name.</summary>
    private static string? CurrentNameOf(string name)
    {
        foreach (var (legacy, current) in BridgeRenames)
        {
            if (string.Equals(name, legacy, StringComparison.OrdinalIgnoreCase))
            {
                return current;
            }
        }

        return null;
    }

    private static bool HasProperty(JsonElement obj, string name)
    {
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
