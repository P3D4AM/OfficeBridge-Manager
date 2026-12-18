using System.Diagnostics;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Infrastructure.Remote;
using OfficeBridgeManager.Infrastructure.Storage;
using OfficeBridgeManager.Infrastructure.Windows;
using Xunit;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// AUDIT FIX D: a process that never exits must be killed with its whole
/// process tree when the timeout fires — the read may not block forever.
/// Uses a REAL hanging process on both platforms (sh on Linux, PowerShell on
/// Windows) — exactly the class of hang v0.1.0 could not survive.
/// </summary>
public sealed class ProcessRunnerTests
{
    private static ProcessStartInfo HangingProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            return new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 30\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
        }

        return new ProcessStartInfo
        {
            FileName = "/bin/sh",
            Arguments = "-c \"sleep 30\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
    }

    [Fact]
    public async Task HangingProcess_IsKilledWithinTheTimeout()
    {
        var start = HangingProcess();
        var watch = Stopwatch.StartNew();

        var outcome = await ProcessRunner.RunAsync(start, TimeSpan.FromSeconds(2), CancellationToken.None);

        watch.Stop();
        Assert.True(outcome.TimedOut, "the hanging process must be reported as timed out");
        Assert.True(watch.Elapsed.TotalSeconds < 15, $"timeout enforcement took {watch.Elapsed.TotalSeconds:0.0}s");
    }

    [Fact]
    public async Task FastProcess_CompletesWithItsOutput()
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c echo hello",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
            : new ProcessStartInfo
            {
                FileName = "/bin/sh",
                Arguments = "-c \"echo hello\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

        var outcome = await ProcessRunner.RunAsync(start, TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.False(outcome.TimedOut);
        Assert.Equal(0, outcome.ExitCode);
        Assert.Contains("hello", outcome.Output);
    }
}

/// <summary>A scheduler fake whose registration outcome is controllable.</summary>
public sealed class FakeTaskScheduler : OfficeBridgeManager.Core.Abstractions.ITaskSchedulerService
{
    public bool RegistrationSucceeds { get; set; } = true;

    public bool Deleted { get; private set; }

    public int RegistrationAttempts { get; private set; }

    public Task<bool> IsTaskRegisteredAsync(CancellationToken ct) => Task.FromResult(false);

    public Task<bool> EnsureBridgeTaskAsync(string taskXml, CancellationToken ct)
    {
        RegistrationAttempts++;
        return Task.FromResult(RegistrationSucceeds);
    }

    public Task<bool> DeleteTaskAsync(CancellationToken ct)
    {
        Deleted = true;
        return Task.FromResult(true);
    }

    public Task<bool> ChangeTaskStateAsync(bool enabled, CancellationToken ct) => Task.FromResult(true);

    public Task<string> GetTaskInfoAsync(CancellationToken ct) => Task.FromResult("Task ثبت نشده است.");
}

/// <summary>
/// AUDIT FIX A: a rejected Task Scheduler registration fails the install and
/// triggers the rollback instead of being declared a success.
/// The xray process execution is faked (process behavior is not under test
/// here — the registration decision path is).
/// </summary>
public sealed class TaskSchedulerFailureTests : IDisposable
{
    private readonly TestPathProvider _paths;
    private readonly FakeTaskScheduler _scheduler = new() { RegistrationSucceeds = false };
    private readonly WindowsBridgeController _controller;

    public TaskSchedulerFailureTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-tasksch-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
        var settings = new SettingsService(_paths);
        settings.Current.Vps.Host = "203.0.113.10";
        settings.Current.Bridge.TargetHost = "192.168.10.20";
        settings.Current.Bridge.TargetPort = 8080;

        // A stub binary at the canonical path so the (real) preparation step succeeds.
        File.WriteAllText(_paths.BridgeXrayPath, "stub-xray");

        _controller = new WindowsBridgeController(_paths, new OfficeBridgeManager.Core.Logic.XrayConfigService(_paths), settings, _scheduler)
        {
            ValidationOverride = (_, _) => Task.FromResult(OfficeBridgeManager.Core.Abstractions.ValidationOutcome.Ok("Test passed")),
            StartProcessOverride = () => Process.GetCurrentProcess().Id,
        };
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
    public async Task RejectedTaskRegistration_FailsTheInstallAndRollsBack()
    {
        var ctx = new OfficeBridgeManager.Core.Models.DeploymentContext
        {
            Settings = new OfficeBridgeManager.Core.Models.AppSettings(),
        };

        var result = await _controller.InstallBridgeAsync(ctx, CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.RollbackPerformed);
        Assert.Contains("Task Scheduler", result.Error);
        Assert.Equal(1, _scheduler.RegistrationAttempts);
        Assert.True(_scheduler.Deleted); // the task registration was rolled back
        Assert.False(File.Exists(_paths.BridgeConfigPath)); // the config write was rolled back
    }

    [Fact]
    public async Task AcceptedTaskRegistration_Proceeds()
    {
        _scheduler.RegistrationSucceeds = true;
        var ctx = new OfficeBridgeManager.Core.Models.DeploymentContext
        {
            Settings = new OfficeBridgeManager.Core.Models.AppSettings(),
        };

        var result = await _controller.InstallBridgeAsync(ctx, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.True(File.Exists(_paths.BridgeConfigPath));
    }
}

/// <summary>AUDIT FIX B: ownership is verified BEFORE the service is stopped.</summary>
public sealed class UninstallOwnershipTests
{
    [Fact]
    public async Task Uninstall_WithForeignUnitUnderOurName_RefusesBeforeStopping()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-uninst-" + Guid.NewGuid().ToString("N"));
        var paths = new TestPathProvider(root);
        var ssh = new FakeSshService { Connected = true };
        var settings = new SettingsService(paths);
        settings.Current.Vps.Host = "203.0.113.10";
        var configs = new OfficeBridgeManager.Core.Logic.XrayConfigService(paths);
        var service = new VpsDeploymentService(ssh, configs, settings, paths);

        // A FOREIGN unit happens to sit at our unit path — must not be stopped.
        ssh.RemoteFiles[WellKnown.RemotePortalUnitPath] = """
            [Unit]
            Description=Foreign service with an unlucky name
            [Service]
            ExecStart=/usr/bin/somethingelse
            """;
        ssh.RemoteFiles[WellKnown.RemotePortalConfigPath] = "{}";

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UninstallPortalAsync(CancellationToken.None));

        // The unit content is read through SFTP (no shell command); the
        // decisive assertion: NO disable/stop command was executed at all
        // against the foreign unit, and the files survived untouched.
        Assert.DoesNotContain(ssh.CommandLog, c => c.Contains("disable", StringComparison.Ordinal));
        Assert.DoesNotContain(ssh.CommandLog, c => c.Contains("stop ", StringComparison.Ordinal));

        // The foreign files survive.
        Assert.True(ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalUnitPath));
        Assert.True(ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Fact]
    public async Task Uninstall_WithOurUnit_RemovesOnlyOurFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-uninst2-" + Guid.NewGuid().ToString("N"));
        var paths = new TestPathProvider(root);
        var ssh = new FakeSshService { Connected = true };
        var settings = new SettingsService(paths);
        var configs = new OfficeBridgeManager.Core.Logic.XrayConfigService(paths);
        var service = new VpsDeploymentService(ssh, configs, settings, paths);

        // Our own unit + config (generated by the real generator → matches fingerprint).
        ssh.RemoteFiles[WellKnown.RemotePortalUnitPath] = configs.GeneratePortalSystemdUnit(settings.Current);
        ssh.RemoteFiles[WellKnown.RemotePortalConfigPath] =
            configs.GeneratePortalConfig(settings.Current, settings.Current.ProfileUuid);

        await service.UninstallPortalAsync(CancellationToken.None);

        Assert.False(ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalUnitPath));
        Assert.False(ssh.RemoteFiles.ContainsKey(WellKnown.RemotePortalConfigPath));
        Assert.Contains(ssh.CommandLog, c => c.Contains("disable --now", StringComparison.Ordinal));

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}
