namespace OfficeBridgeManager.Core.Models;

/// <summary>One stored backup version of the OfficeBridge deployment.</summary>
public sealed class BackupEntry
{
    public required string Id { get; init; }

    /// <summary>UTC timestamp of creation.</summary>
    public required DateTime CreatedAtUtc { get; init; }

    /// <summary>Profile UUID active at backup time.</summary>
    public Guid? ProfileUuid { get; init; }

    /// <summary>Role name → file name inside the backup folder.</summary>
    public required IReadOnlyDictionary<string, string> Files { get; init; }

    /// <summary>"auto-deploy" or "manual".</summary>
    public required string Source { get; init; }

    public string? Note { get; init; }

    /// <summary>Free-form summary shown in the UI (which parts were captured).</summary>
    public string? CapturedSummary { get; init; }
}

/// <summary>Serialized list of backups (backups.json).</summary>
public sealed class BackupCatalog
{
    public List<BackupEntry> Entries { get; set; } = new();
}
