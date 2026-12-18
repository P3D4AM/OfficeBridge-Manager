using System.Text.Json.Nodes;

namespace OfficeBridgeManager.Core.Models;

/// <summary>How well the detected Sanaei / X-UI panel is known to OfficeBridge.</summary>
public enum SanaeiSupport
{
    /// <summary>Exactly the reference version the integration was built against.</summary>
    Supported,

    /// <summary>Version detected but unverified — diagnostics only, changes disabled.</summary>
    Unverified,

    /// <summary>Version or structure could not be determined — changes disabled.</summary>
    Unknown,
}

/// <summary>One inbound row of the panel database (read-only view).</summary>
public sealed record SanaeiInboundInfo(
    int Id,
    string Tag,
    int Port,
    string Protocol,
    bool Enable,
    int ClientCount,
    string? Remark,
    string? SettingsJson);

/// <summary>
/// Read-only snapshot of the detected Sanaei / X-UI panel: versions, database
/// structure, template and inbounds. No credential, UUID or user value is
/// ever copied out beyond what the routing merge itself needs.
/// </summary>
public sealed class SanaeiPanelSnapshot
{
    public required bool PanelBinaryFound { get; init; }

    /// <summary>e.g. "3.12.0" — null when not determinable.</summary>
    public string? PanelVersion { get; init; }

    public required SanaeiSupport Support { get; init; }

    /// <summary>Xray-core version the panel ships with.</summary>
    public string? XrayCoreVersion { get; init; }

    public required string DbPath { get; init; }

    public required bool DbReadable { get; init; }

    public required bool Sqlite3Available { get; init; }

    /// <summary>The settings table exists and xrayTemplateConfig row is present.</summary>
    public required bool TemplateKeyExists { get; init; }

    /// <summary>Number of settings rows carrying the template key (must be exactly 1).</summary>
    public required int TemplateKeyRowCount { get; init; }

    /// <summary>Current xrayTemplateConfig JSON (template = routing/outbounds section).</summary>
    public string? TemplateJson { get; init; }

    public required IReadOnlyList<SanaeiInboundInfo> Inbounds { get; init; }

    /// <summary>Human-readable diagnostics (Persian) for the UI/report.</summary>
    public string? Detail { get; init; }

    /// <summary>True when changes to this panel are allowed at all.</summary>
    public bool ChangesAllowed
        => Support == SanaeiSupport.Supported
           && DbReadable
           && Sqlite3Available
           && TemplateKeyExists
           && TemplateKeyRowCount == 1;
}

/// <summary>Outcome of merging the OfficeBridge pieces into the xray template.</summary>
public sealed class SanaeiMergePlan
{
    /// <summary>False when nothing had to change (idempotent rerun).</summary>
    public required bool NeedsChanges { get; init; }

    /// <summary>The merged template JSON — null when unchanged or conflicted.</summary>
    public string? NewTemplateJson { get; init; }

    /// <summary>The template that should be validated/applied (new or current).</summary>
    public required string EffectiveTemplateJson { get; init; }

    /// <summary>Human-readable list of intended changes (Persian, for Diff UI).</summary>
    public required IReadOnlyList<string> Changes { get; init; }

    /// <summary>Non-null when the merge must be aborted (tag conflict etc.).</summary>
    public string? Conflict { get; init; }

    /// <summary>Position (index) where the routing rule was/will be placed.</summary>
    public int RuleIndex { get; init; } = -1;

    public static SanaeiMergePlan ConflictAbort(string reason, string currentTemplateJson)
        => new()
        {
            NeedsChanges = false,
            EffectiveTemplateJson = currentTemplateJson,
            Changes = Array.Empty<string>(),
            Conflict = reason,
        };
}

/// <summary>Result of applying (or rolling back) the Sanaei integration.</summary>
public sealed record SanaeiApplyResult(
    bool Success,
    string? Error,
    string? Detail,
    bool RollbackPerformed,
    string? RollbackReport);

/// <summary>
/// The full candidate xray config (template + DB inbounds) used for
/// <c>xray run -test</c> validation — exactly what the panel would generate.
/// </summary>
public static class SanaeiCandidateConfig
{
    public static string Build(string templateJson, IReadOnlyList<SanaeiInboundInfo> inbounds)
    {
        var root = JsonNode.Parse(templateJson)!.AsObject();
        var array = new JsonArray();
        foreach (var inbound in inbounds)
        {
            var node = new JsonObject
            {
                ["tag"] = inbound.Tag,
                ["port"] = inbound.Port,
                ["protocol"] = inbound.Protocol,
            };
            if (!string.IsNullOrWhiteSpace(inbound.SettingsJson)
                && JsonNode.Parse(inbound.SettingsJson) is JsonObject settings)
            {
                node["settings"] = settings.DeepClone();
            }

            array.Add(node);
        }

        root["inbounds"] = array;
        return root.ToJsonString();
    }
}
