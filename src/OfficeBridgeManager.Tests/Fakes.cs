using System.Text.Json;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Infrastructure.Remote;
using OfficeBridgeManager.Infrastructure.Reporting;
using OfficeBridgeManager.Infrastructure.Storage;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// In-memory SSH+SFTP fake with a small POSIX-ish command interpreter,
/// enough to exercise the REAL VpsDeploymentService safety logic.
/// </summary>
public sealed class FakeSshService : ISshService
{
    public readonly Dictionary<string, string> RemoteFiles = new(StringComparer.Ordinal);
    public readonly List<string> CommandLog = new();

    public bool Connected;
    public bool XrayTestSucceeds = true;
    public string SsOutput = string.Empty;
    public string CurlOutput = "302|http://127.0.0.1/Cartables/Cartables/HomePage";
    public bool CertMatches = true;
    public string CertEndDate = "notAfter=Dec 31 23:59:59 2027 GMT";
    public bool ServiceActive = true;
    public bool RefuseConnection;

#pragma warning disable CS0067 // The fake exposes the event for API completeness.
    public event HostKeyConfirmationHandler? HostKeyConfirmationRequired;
#pragma warning restore CS0067

    public bool HostKeyWasConfirmedThisSession { get; private set; }

    public string? LastHostFingerprintSha256 { get; private set; } = "fingerprint-sha256";

    public bool IsConnected => Connected && !RefuseConnection;

    public string? ConnectedHost => IsConnected ? "85.9.106.5" : null;

    public Task ConnectAsync(SshConnectOptions options, CancellationToken ct)
    {
        if (RefuseConnection)
        {
            throw new InvalidOperationException("اتصال SSH به سرور برقرار نشد");
        }

        Connected = true;
        return Task.CompletedTask;
    }

    public void Disconnect() => Connected = false;

    public Task<RemoteCommandResult> RunCommandAsync(string command, CancellationToken ct)
    {
        CommandLog.Add(command);
        var result = Interpret(command);
        return Task.FromResult(result);
    }

    public Task<bool> FileExistsAsync(string remotePath, CancellationToken ct)
        => Task.FromResult(RemoteFiles.ContainsKey(remotePath));

    public Task<string?> ReadTextFileAsync(string remotePath, CancellationToken ct)
        => Task.FromResult(RemoteFiles.TryGetValue(remotePath, out var content) ? content : null);

    public Task WriteTextFileAsync(string remotePath, string content, CancellationToken ct)
    {
        RemoteFiles[remotePath] = content;
        return Task.CompletedTask;
    }

    public Task DownloadFileAsync(string remotePath, string localDestinationPath, CancellationToken ct)
    {
        if (RemoteFiles.TryGetValue(remotePath, out var content))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(localDestinationPath)!);
            File.WriteAllText(localDestinationPath, content);
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
    }

    private RemoteCommandResult Interpret(string command)
    {
        var ok = new RemoteCommandResult(0, string.Empty, string.Empty);

        if (command.StartsWith("mkdir -p ", StringComparison.Ordinal)
            || command.StartsWith("systemctl daemon-reload", StringComparison.Ordinal)
            || command.StartsWith("systemctl enable ", StringComparison.Ordinal)
            || command.StartsWith("systemctl restart ", StringComparison.Ordinal)
            || command.StartsWith("systemctl start ", StringComparison.Ordinal)
            || command.StartsWith("systemctl stop ", StringComparison.Ordinal)
            || command.StartsWith("systemctl disable ", StringComparison.Ordinal)
            || command.StartsWith("chmod ", StringComparison.Ordinal))
        {
            if (command.StartsWith("systemctl restart ", StringComparison.Ordinal) && !ServiceActive)
            {
                // restart attempts to bring service up but it stays failed
                return new RemoteCommandResult(1, "Job failed", "failed");
            }

            return ok;
        }

        if (command.StartsWith("rm -f ", StringComparison.Ordinal))
        {
            var path = ExtractSingleQuoted(command, 2);
            RemoteFiles.Remove(path);
            return ok;
        }

        if (command.StartsWith("mv -f ", StringComparison.Ordinal))
        {
            var from = ExtractSingleQuoted(command, 2);
            var to = ExtractSingleQuoted(command, from.Length + 9);
            if (RemoteFiles.TryGetValue(from, out var content))
            {
                RemoteFiles[to] = content;
                RemoteFiles.Remove(from);
            }

            return ok;
        }

        if (command.StartsWith("test -e ", StringComparison.Ordinal))
        {
            var path = ExtractSingleQuoted(command, 2);
            if (RemoteFiles.ContainsKey(path) || path == "/usr/local/x-ui/bin/xray-linux-amd64")
            {
                return new RemoteCommandResult(0, "EXISTS", string.Empty);
            }

            return new RemoteCommandResult(1, string.Empty, "not found");
        }

        if (command.StartsWith("test -r ", StringComparison.Ordinal))
        {
            var path = ExtractSingleQuoted(command, 2);
            return RemoteFiles.ContainsKey(path)
                ? new RemoteCommandResult(0, "OK", string.Empty)
                : new RemoteCommandResult(0, "NO", string.Empty);
        }

        if (command.StartsWith("systemctl is-active ", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, ServiceActive ? "active" : "failed", string.Empty);
        }

        if (command.StartsWith("systemctl is-enabled ", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, "enabled", string.Empty);
        }

        if (command.StartsWith("systemctl show ", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, "4242", string.Empty);
        }

        if (command.Contains(" run -test -c ", StringComparison.Ordinal))
        {
            var configPath = ExtractSingleQuoted(command, command.IndexOf("-c ", StringComparison.Ordinal) + 3);
            if (!RemoteFiles.TryGetValue(configPath, out var config))
            {
                return new RemoteCommandResult(23, "no config", string.Empty);
            }

            if (!XrayTestSucceeds || !IsValidJson(config))
            {
                return new RemoteCommandResult(23, "invalid config", "parse error");
            }

            return new RemoteCommandResult(0, "Test passed", string.Empty);
        }

        if (command.StartsWith("ss ", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, SsOutput, string.Empty);
        }

        if (command.StartsWith("curl ", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, CurlOutput, string.Empty);
        }

        if (command.Contains("openssl x509", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, CertEndDate, string.Empty);
        }

        if (command.Contains("openssl", StringComparison.Ordinal))
        {
            var hash = CertMatches ? "aaaa…hash" : "bbbb…hash";
            return new RemoteCommandResult(0, hash, string.Empty);
        }

        if (command.StartsWith("cat ", StringComparison.Ordinal))
        {
            var path = ExtractSingleQuoted(command, 2);
            return RemoteFiles.TryGetValue(path, out var content)
                ? new RemoteCommandResult(0, content, string.Empty)
                : new RemoteCommandResult(1, string.Empty, "not found");
        }

        if (command.Contains("/etc/os-release", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, "debian|12|Debian GNU/Linux 12|Linux 6.1", string.Empty);
        }

        if (command.Contains("id -u", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, "0", string.Empty);
        }

        if (command.StartsWith("command -v ", StringComparison.Ordinal))
        {
            var tool = ExtractSingleQuoted(command, 2);
            return new RemoteCommandResult(0, "/usr/bin/" + tool, string.Empty);
        }

        if (command.Contains("/run/systemd/system", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, "YES", string.Empty);
        }

        if (command.Contains(" version", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, "Xray 26.11.9 (Xray, Penetrates Everything) 202611...", string.Empty);
        }

        if (command.StartsWith("journalctl ", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, string.Empty, string.Empty);
        }

        if (command.Contains("sha256sum", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, "abcdef0123", string.Empty);
        }

        return new RemoteCommandResult(127, "unknown command: " + command, string.Empty);
    }

    private static string ExtractSingleQuoted(string command, int start)
    {
        var first = command.IndexOf('\'', start);
        if (first < 0)
        {
            return string.Empty;
        }

        var second = command.IndexOf('\'', first + 1);
        return command[(first + 1)..(second < 0 ? command.Length : second)];
    }

    private static bool IsValidJson(string json)
    {
        try
        {
            using var _ = JsonDocument.Parse(json);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string?> _secrets = new();

    public Task SaveSecretAsync(string key, string? value, CancellationToken ct)
    {
        _secrets[key] = value;
        return Task.CompletedTask;
    }

    public Task<string?> GetSecretAsync(string key, CancellationToken ct)
        => Task.FromResult(_secrets.TryGetValue(key, out var value) ? value : null);

    public Task DeleteSecretAsync(string key, CancellationToken ct)
    {
        _secrets.Remove(key);
        return Task.CompletedTask;
    }
}

public sealed class FakeSystemProbe : ISystemProbe
{
    public bool IsElevated { get; set; } = true;

    public bool Is64Bit { get; set; } = true;

    public WindowsSystemInfo GetWindowsInfo() => new(
        "Windows 11",
        "10.0.26100",
        "26100",
        "X64",
        Is64Bit,
        IsElevated);
}

public sealed class FakeBridgeDeploymentService : IBridgeDeploymentService
{
    public readonly List<string> Calls = new();
    public bool FailInstall { get; set; }
    public bool FailPrepare { get; set; }
    public XrayBinaryInfo Binary { get; set; } = new(
        @"C:\Program Files\v2rayN Desktop\bin\xray\xray.exe", true, "Xray 26.11.9", "abc123", 30_000_000);

    private readonly IPathProvider _paths;

    public FakeBridgeDeploymentService(IPathProvider paths)
    {
        _paths = paths;
    }

    public Task<XrayBinaryInfo> LocateWindowsXrayAsync(CancellationToken ct) => Task.FromResult(Binary);

    public Task<XrayBinaryInfo> PrepareLocalXrayAsync(CancellationToken ct)
    {
        Calls.Add("prepare");
        if (FailPrepare)
        {
            throw new FileNotFoundException("xray.exe not found");
        }

        return Task.FromResult(Binary);
    }

    public Task<BridgeInstallResult> InstallBridgeAsync(DeploymentContext ctx, CancellationToken ct)
    {
        Calls.Add("install");
        if (FailInstall)
        {
            Calls.Add("rollback");
            return Task.FromResult(new BridgeInstallResult(false, "خطای شبیه‌سازی‌شده نصب Bridge", null, true, "بازگردانی Bridge انجام شد"));
        }

        Directory.CreateDirectory(_paths.ProgramDataDir);
        File.WriteAllText(_paths.BridgeConfigPath, ctx.BridgeConfigJson ?? "{}");
        Calls.Add("task-registered");
        return Task.FromResult(new BridgeInstallResult(true, null, "نصب شد", false, null));
    }

    public Task<ServiceSnapshot> GetBridgeStatusAsync(CancellationToken ct)
        => Task.FromResult(new ServiceSnapshot
        {
            Kind = ManagedServiceKind.Bridge,
            State = ServiceState.Running,
            Enabled = true,
            Pid = 1111,
        });

    public Task<ServiceControlResult> ControlBridgeAsync(ServiceAction action, CancellationToken ct)
        => Task.FromResult(new ServiceControlResult
        {
            Action = action,
            Kind = ManagedServiceKind.Bridge,
            Success = true,
            Message = "ok",
        });

    public Task<ValidationOutcome> ValidateLocalConfigAsync(string localConfigPath, CancellationToken ct)
        => Task.FromResult(ValidationOutcome.Ok("Test passed"));

    public Task RollbackBridgeAsync(BackupEntry? backup, bool wasRunningBefore, CancellationToken ct)
    {
        Calls.Add("rollback");
        return Task.CompletedTask;
    }

    public Task UninstallBridgeAsync(bool removeFiles, CancellationToken ct)
    {
        Calls.Add("uninstall");
        return Task.CompletedTask;
    }
}

public sealed class FakeCertificateInspector : ICertificateInspector
{
    public CertificateReport Report { get; set; } = new(
        true, true, DateTime.UtcNow.AddDays(90), 90, true, true, "CN=85.9.106.5", "Let's Encrypt", "OK");

    public Task<CertificateReport> InspectAsync(CancellationToken ct) => Task.FromResult(Report);
}

public sealed class FakeEndToEndTester : IEndToEndTester
{
    public EndToEndResult Result { get; set; } = new()
    {
        Success = true,
        HttpCode = 302,
        RedirectLocation = "/Cartables/Cartables/HomePage",
        Detail = "پاسخ 302 — موفق.",
    };

    public Task<EndToEndResult> TestViaPortalAsync(CancellationToken ct) => Task.FromResult(Result);
}

public sealed class FakeTcpProbe : ITcpProbe
{
    public bool Reachable { get; set; } = true;

    public Task<bool> CanConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
        => Task.FromResult(Reachable);
}

public sealed class RecordingInteraction : IDeploymentInteraction
{
    public bool ApproveSummary { get; set; } = true;

    public HostKeyDecision HostKeyDecision { get; set; } = HostKeyDecision.AcceptAndStore;

    public List<HostKeyFingerprintInfo> HostKeys { get; } = new();

    public int SummaryRequests { get; private set; }

    public Task<HostKeyDecision> ConfirmHostKeyAsync(HostKeyFingerprintInfo fingerprint, CancellationToken ct)
    {
        HostKeys.Add(fingerprint);
        return Task.FromResult(HostKeyDecision);
    }

    public Task<bool> ConfirmDeploymentAsync(DeploymentSummary summary, CancellationToken ct)
    {
        SummaryRequests++;
        return Task.FromResult(ApproveSummary);
    }
}

public sealed class TestPathProvider : PathProvider
{
    public TestPathProvider(string root)
        : base(root)
    {
        EnsureDirectories();
    }
}

/// <summary>Composes real Core+Infra services against fakes for orchestrator tests.</summary>
public sealed class TestHarness : IDisposable
{
    public readonly string Root;
    public readonly FakeSshService Ssh = new() { Connected = true };
    public readonly FakeSystemProbe System = new();
    public readonly FakeBridgeDeploymentService Bridge;
    public readonly FakeCertificateInspector Certificates = new();
    public readonly FakeEndToEndTester E2E = new();
    public readonly FakeTcpProbe TcpProbe = new();
    public readonly RecordingInteraction Interaction = new();
    public readonly InMemorySecretStore Secrets = new();
    public readonly TestPathProvider Paths;
    public readonly SettingsService Settings;
    public readonly XrayConfigService Configs;
    public readonly VpsDeploymentService Vps;
    public readonly BackupService Backups;
    public readonly ReportService Reports;
    public readonly DeploymentOrchestrator Orchestrator;

    public TestHarness()
    {
        Root = Path.Combine(Path.GetTempPath(), "obm-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Paths = new TestPathProvider(Root);
        Settings = new SettingsService(Paths);
        Secrets.SaveSecretAsync("ssh-password", "test", CancellationToken.None).GetAwaiter().GetResult();
        Configs = new XrayConfigService(Paths);
        Vps = new VpsDeploymentService(Ssh, Configs, Settings, Paths);
        Bridge = new FakeBridgeDeploymentService(Paths);
        Backups = new BackupService(Paths, Ssh, Vps, Bridge, Settings, Configs);
        Reports = new ReportService(Paths);
        Orchestrator = new DeploymentOrchestrator(
            System, Ssh, Vps, Bridge, Configs, Certificates, Backups, E2E, Interaction, Reports, Settings, Secrets, Paths, TcpProbe);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}
