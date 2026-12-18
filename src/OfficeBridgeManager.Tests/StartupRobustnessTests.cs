using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Infrastructure;
using OfficeBridgeManager.Infrastructure.Storage;
using Xunit;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// Startup robustness scenarios (mission: diagnose and fix the startup NRE):
/// missing / valid / partial / null-heavy / corrupt settings, light+dark theme
/// values, Wizard-vs-Dashboard first-page decision and DI resolvability.
/// </summary>
public sealed class SettingsRobustnessTests : IDisposable
{
    private readonly TestPathProvider _paths;

    public SettingsRobustnessTests()
    {
        _paths = new TestPathProvider(Path.Combine(Path.GetTempPath(), "obm-robust-" + Guid.NewGuid().ToString("N")));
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

    private void WriteSettingsFile(string json) => File.WriteAllText(_paths.SettingsFilePath, json);

    // ---- Scenario: first run with no settings file ----
    [Fact]
    public void MissingSettingsFile_ProducesSafeDefaults()
    {
        var service = new SettingsService(_paths);

        Assert.NotNull(service.Current);
        Assert.NotNull(service.Current.Vps);
        Assert.NotNull(service.Current.Bridge);
        Assert.Equal(WellKnown.DefaultVpsHost, service.Current.Vps.Host);
        Assert.Equal(WellKnown.DefaultSshPort, service.Current.Vps.SshPort);
        Assert.Equal(WellKnown.DefaultPortalPort, service.Current.Vps.PortalPort);
        Assert.Equal(WellKnown.DefaultCrmHost, service.Current.Bridge.CrmHost);
        Assert.Equal(WellKnown.DefaultCrmPort, service.Current.Bridge.CrmPort);
        Assert.Equal(ThemePreference.Dark, service.Current.Theme);
        Assert.NotEqual(Guid.Empty, service.Current.ProfileUuid);
    }

    // ---- Scenario: valid settings must survive a restart unchanged ----
    [Fact]
    public async Task ValidSettings_RoundTrip_PreservesEverything()
    {
        var first = new SettingsService(_paths);
        var settings = first.Current;
        var originalUuid = settings.ProfileUuid;
        settings.Vps.Host = "198.51.100.7";
        settings.Vps.SshPort = 2222;
        settings.Vps.SshUsername = "deploy";
        settings.Vps.AuthMode = SshAuthMode.PrivateKey;
        settings.Vps.PortalPort = 2443;
        settings.Bridge.CrmHost = "10.0.0.55";
        settings.Bridge.CrmPort = 800;
        settings.AcceptedHostFingerprintSha256 = "sha256-fingerprint";
        settings.Theme = ThemePreference.Light;
        settings.InitialSetupCompleted = true;
        await first.SaveAsync(settings, CancellationToken.None);

        var reloaded = new SettingsService(_paths).Current;

        Assert.Equal("198.51.100.7", reloaded.Vps.Host);
        Assert.Equal(2222, reloaded.Vps.SshPort);
        Assert.Equal("deploy", reloaded.Vps.SshUsername);
        Assert.Equal(SshAuthMode.PrivateKey, reloaded.Vps.AuthMode);
        Assert.Equal("10.0.0.55", reloaded.Bridge.CrmHost);
        Assert.Equal("sha256-fingerprint", reloaded.AcceptedHostFingerprintSha256);
        Assert.Equal(ThemePreference.Light, reloaded.Theme);
        Assert.True(reloaded.InitialSetupCompleted);
        Assert.Equal(originalUuid, reloaded.ProfileUuid);
    }

    // ---- Scenario: incomplete (partial) settings ----
    [Fact]
    public void EmptyObjectJson_NestedSectionsGetDefaults()
    {
        WriteSettingsFile("{}");
        var service = new SettingsService(_paths);

        Assert.Equal(WellKnown.DefaultVpsHost, service.Current.Vps.Host);
        Assert.Equal(WellKnown.DefaultCrmHost, service.Current.Bridge.CrmHost);
        Assert.Equal(ThemePreference.Dark, service.Current.Theme);
        Assert.NotEqual(Guid.Empty, service.Current.ProfileUuid);
    }

    // ---- Scenario: explicit null sections (the NRE class of input) ----
    [Fact]
    public void NullSections_AreReplacedByDefaults_NotNull()
    {
        WriteSettingsFile("""{ "vps": null, "bridge": null }""");
        var service = new SettingsService(_paths);

        // Before the fix these were null and threw NullReferenceException
        // the moment any consumer touched Vps.Host / Bridge.CrmHost.
        Assert.NotNull(service.Current.Vps);
        Assert.NotNull(service.Current.Bridge);
        Assert.Equal(WellKnown.DefaultVpsHost, service.Current.Vps.Host);
        Assert.Equal(WellKnown.DefaultCrmHost, service.Current.Bridge.CrmHost);
    }

    // ---- Scenario: null scalars must not wipe the other user values ----
    [Fact]
    public void NullScalars_PreserveOtherValues_AndFillDefaults()
    {
        WriteSettingsFile("""
        {
          "vps": { "host": "203.0.113.9" },
          "theme": null,
          "profileUuid": null,
          "initialSetupCompleted": null,
          "acceptedHostFingerprintSha256": "fp-keep-me"
        }
        """);
        var service = new SettingsService(_paths);

        Assert.Equal("203.0.113.9", service.Current.Vps.Host);
        Assert.Equal("fp-keep-me", service.Current.AcceptedHostFingerprintSha256);
        Assert.Equal(ThemePreference.Dark, service.Current.Theme);
        Assert.NotEqual(Guid.Empty, service.Current.ProfileUuid);
        Assert.False(service.Current.InitialSetupCompleted);
    }

    // ---- Scenario: null strings inside a section ----
    [Fact]
    public void NullStrings_FillDefaults_ValidValuesPreserved()
    {
        WriteSettingsFile("""
        {
          "vps": { "host": null, "sshUsername": null, "sshPort": 2223 },
          "bridge": { "crmHost": null, "crmPort": 800 }
        }
        """);
        var service = new SettingsService(_paths);

        Assert.Equal(WellKnown.DefaultVpsHost, service.Current.Vps.Host);
        Assert.Equal(WellKnown.DefaultSshUsername, service.Current.Vps.SshUsername);
        Assert.Equal(2223, service.Current.Vps.SshPort);
        Assert.Equal(WellKnown.DefaultCrmHost, service.Current.Bridge.CrmHost);
        Assert.Equal(800, service.Current.Bridge.CrmPort);
    }

    // ---- Scenario: corrupt / empty / null-literal / wrong-shape files ----
    [Theory]
    [InlineData("{ not json at all")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"theme\": \"not an enum value\"}")]
    [InlineData("{\"profileUuid\": \"not-a-guid\"}")]
    public void UnparsableSettingsFile_FallsBackToSafeDefaults(string json)
    {
        WriteSettingsFile(json);
        var service = new SettingsService(_paths);

        Assert.NotNull(service.Current);
        Assert.NotNull(service.Current.Vps);
        Assert.NotNull(service.Current.Bridge);
        Assert.Equal(WellKnown.DefaultVpsHost, service.Current.Vps.Host);
        Assert.NotEqual(Guid.Empty, service.Current.ProfileUuid);
    }

    // ---- Scenario: light and dark theme values ----
    [Theory]
    [InlineData("\"Light\"", ThemePreference.Light)]
    [InlineData("\"Dark\"", ThemePreference.Dark)]
    [InlineData("\"System\"", ThemePreference.System)]
    [InlineData("99", ThemePreference.Dark)] // out-of-range number → defined default
    public void ThemeValues_AreAlwaysDefined(string rawValue, ThemePreference expected)
    {
        WriteSettingsFile($"{{ \"theme\": {rawValue} }}");
        var service = new SettingsService(_paths);

        Assert.Equal(expected, service.Current.Theme);
        Assert.True(Enum.IsDefined(service.Current.Theme));
    }

    // ---- Scenario: Wizard vs Dashboard first page ----
    [Fact]
    public async Task WizardAndDashboardFlags_SurviveReload()
    {
        // First run → Wizard.
        var first = new SettingsService(_paths);
        Assert.False(first.Current.InitialSetupCompleted);

        // Completed wizard → Dashboard.
        first.Current.InitialSetupCompleted = true;
        await first.SaveAsync(first.Current, CancellationToken.None);

        var second = new SettingsService(_paths);
        Assert.True(second.Current.InitialSetupCompleted);
    }

    // ---- Scenario: a DI-built settings service resolves with a normalized snapshot ----
    [Fact]
    public void DependencyInjection_BuildsAndResolvesSettings()
    {
        var provider = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddInfrastructure(_paths.ProgramDataDir)
            .BuildServiceProvider();

        var settings = provider.GetRequiredService<Core.Abstractions.ISettingsService>();

        Assert.Same(settings.Current, settings.Current);
        Assert.NotNull(settings.Current.Vps);
        Assert.NotNull(settings.Current.Bridge);
        Assert.NotNull(provider.GetRequiredService<Serilog.ILogger>());
    }
}

/// <summary>
/// StartupLog contract: run header, stage begin/end, full exception chains
/// (type, message, stack trace, inner exceptions), crash reports and pruning.
/// No settings values or secrets are ever written.
/// </summary>
public sealed class StartupLogTests : IDisposable
{
    private readonly string _dir;

    public StartupLogTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "obm-startuplog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        StartupLog.UseDirectory(_dir);
    }

    public void Dispose()
    {
        StartupLog.UseDirectory(null);
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    private string ReadLog() => File.ReadAllText(StartupLog.RunLogPath!);

    [Fact]
    public void StartRun_WritesEnvironmentHeader()
    {
        StartupLog.StartRun("0.1.0-test");

        Assert.True(File.Exists(StartupLog.RunLogPath));
        var content = ReadLog();
        Assert.Contains("Run started", content);
        Assert.Contains("Version     : 0.1.0-test", content);
        Assert.Contains("PID", content);
    }

    [Fact]
    public void Info_WritesTimestampedEntry()
    {
        StartupLog.StartRun("t");
        StartupLog.Info("STARTUP COMPLETE — MainWindow shown");

        Assert.Contains("STARTUP COMPLETE — MainWindow shown", ReadLog());
    }

    [Fact]
    public void Exception_ContainsTypeMessageStackTraceAndStage()
    {
        StartupLog.StartRun("t");

        try
        {
            throw new InvalidOperationException("boom-message");
        }
        catch (Exception ex)
        {
            StartupLog.Exception(ex, "Build DI container");
        }

        var content = ReadLog();
        Assert.Contains("[EXCEPTION] Stage: Build DI container", content);
        Assert.Contains("System.InvalidOperationException", content);
        Assert.Contains("boom-message", content);
        Assert.Contains("Exception_ContainsTypeMessageStackTraceAndStage", content); // stack frame of the throwing test
    }

    [Fact]
    public void Exception_WalksTheFullInnerChain()
    {
        StartupLog.StartRun("t");
        var outer = new ApplicationException("outer",
            new FormatException("inner-1",
                new KeyNotFoundException("inner-2")));

        StartupLog.Exception(outer, "Settings load");

        var content = ReadLog();
        Assert.Contains("outer", content);
        Assert.Contains("inner-1", content);
        Assert.Contains("inner-2", content);
        Assert.Contains("[1] Type", content);
        Assert.Contains("[2] Type", content);
    }

    [Fact]
    public void RunStage_LogsBeginAndEnd_ThenCompletes()
    {
        StartupLog.StartRun("t");

        var result = StartupLog.RunStage("Show MainWindow", () => 42);

        Assert.Equal(42, result);
        var content = ReadLog();
        Assert.Contains("[STAGE-BEGIN] Show MainWindow", content);
        Assert.Contains("[STAGE-END] Show MainWindow (ok,", content);
    }

    [Fact]
    public void RunStage_LogsFailureWithStackTrace_AndRethrows()
    {
        StartupLog.StartRun("t");

        var thrown = Assert.Throws<InvalidOperationException>(() =>
            StartupLog.RunStage("MainWindow creation", () => throw new InvalidOperationException("stage-failure")));

        Assert.Equal("stage-failure", thrown.Message);
        var content = ReadLog();
        Assert.Contains("[STAGE-END] MainWindow creation (FAILED", content);
        Assert.Contains("[FATAL] Stage: MainWindow creation", content);
        Assert.Contains("RunStage_LogsFailureWithStackTrace_AndRethrows", content); // stack trace captured
    }

    [Fact]
    public void WriteCrashReport_CreatesDedicatedCrashFile()
    {
        StartupLog.StartRun("t");
        var ex = new NullReferenceException("nre-evidence");

        StartupLog.WriteCrashReport(ex, source: "App.OnStartup");

        var crashFiles = Directory.GetFiles(_dir, "crash-*.log");
        Assert.NotEmpty(crashFiles);
        var content = File.ReadAllText(crashFiles[0]);
        Assert.Contains("CRASH REPORT — App.OnStartup", content);
        Assert.Contains("NullReferenceException", content);
        Assert.Contains("nre-evidence", content);
    }

    [Fact]
    public void PruneOldLogs_KeepsOnlyNewestFiles()
    {
        for (var i = 0; i < 15; i++)
        {
            var path = Path.Combine(_dir, $"startup-old-{i:D2}.log");
            File.WriteAllText(path, "old");
            File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-i));
        }

        StartupLog.StartRun("t");

        Assert.True(Directory.GetFiles(_dir, "*.log").Length <= 10);
    }

    [Fact]
    public void Logging_NeverThrows_EvenWithoutStartRun()
    {
        StartupLog.UseDirectory(null); // default dir may be unwritable in some environments

        StartupLog.Info("should not throw");
        StartupLog.Exception(new Exception("should not throw either"));
        StartupLog.WriteCrashReport(new Exception("still should not throw"), "test");
    }

    [Fact]
    public void Logging_NeverWritesSettingsOrSecretValues()
    {
        StartupLog.StartRun("t");
        var settings = new AppSettings();
        settings.Normalize();
        var secretLike = "SshPassword=Sup3rS3cret!";
        var exception = new Exception("Startup diagnostics must stay generic; " + secretLike + " is a test marker");

        StartupLog.Exception(exception, "Settings load");

        // The logger only records what it is handed — it never dumps settings
        // objects itself. Assert the settings JSON representation never leaks
        // (the serializer output contains the UUID/host defaults).
        var serialized = JsonSerializer.Serialize(settings, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var content = ReadLog();
        Assert.DoesNotContain(serialized, content);
        Assert.DoesNotContain(settings.ProfileUuid.ToString(), content);
    }
}
