using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;

namespace OfficeBridgeManager.Infrastructure.Storage;

/// <summary>
/// Canonical locations under C:\ProgramData\OfficeBridge (overridable for tests).
/// The folder is shared between the interactive app (administrator) and the
/// SYSTEM scheduled task, so it must live in machine-wide ProgramData.
/// </summary>
public class PathProvider : IPathProvider
{
    private readonly string _root;

    public PathProvider()
        : this(null)
    {
    }

    /// <param name="rootOverride">For tests: use a temp directory instead of ProgramData.</param>
    public PathProvider(string? rootOverride)
    {
        _root = string.IsNullOrWhiteSpace(rootOverride)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                WellKnown.ProgramDataFolderName)
            : rootOverride;
    }

    public string ProgramDataDir => _root;

    public string BridgeConfigPath => Path.Combine(_root, WellKnown.BridgeConfigFileName);

    public string BridgeXrayPath => Path.Combine(_root, WellKnown.BridgeXrayFileName);

    public string BridgeTaskXmlPath => Path.Combine(_root, "OfficeBridge.task.xml");

    public string SettingsFilePath => Path.Combine(_root, "settings.json");

    public string SecretsFilePath => Path.Combine(_root, "secrets.dat");

    public string LogsDir => Path.Combine(_root, "logs");

    public string ReportsDir => Path.Combine(_root, "reports");

    public string BackupsDir => Path.Combine(_root, "backups");

    public string TempDir => Path.Combine(_root, "temp");

    public string ApplicationLogPath => Path.Combine(LogsDir, "app.log");

    public string XrayAccessLogPath => Path.Combine(LogsDir, "access.log");

    public string XrayErrorLogPath => Path.Combine(LogsDir, "error.log");

    public void EnsureDirectories()
    {
        foreach (var dir in new[] { _root, LogsDir, ReportsDir, BackupsDir, TempDir })
        {
            Directory.CreateDirectory(dir);
        }
    }
}
