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
    public string CurlOutput = "302|http://internal-service.example/";
    public bool CertMatches = true;
    public string CertEndDate = "notAfter=Dec 31 23:59:59 2027 GMT";
    public bool ServiceActive = true;
    public bool RefuseConnection;

    // ---- Sanaei / X-UI panel simulation ----
    /// <summary>settings table of the fake panel database.</summary>
    public readonly Dictionary<string, string> SanaeiSettings = new(StringComparer.Ordinal)
    {
        ["xrayTemplateConfig"] = SanaeiFixture.DefaultTemplate,
    };

    /// <summary>Snapshots created through ".backup" (path → settings copy).</summary>
    public readonly Dictionary<string, Dictionary<string, string>> SanaeiBackups = new(StringComparer.Ordinal);

    /// <summary>inbound rows of the fake panel, as sqlite3 -json returns them.</summary>
    public string SanaeiInboundJson = SanaeiFixture.DefaultInboundRows;

    public string PanelVersion = "3.12.0";

    /// <summary>When false, the panel "forgets" to regenerate its runtime config (failure simulation).</summary>
    public bool SanaeiRegeneratesConfig = true;

    public bool Sqlite3Present = true;

    // ---- Caddy simulation ----
    public string CaddyVersionOutput = "v2.10.2";

    public string CaddyUnitOutput =
        "# /etc/systemd/system/caddy.service\nExecStart=/usr/bin/caddy run --adapter caddyfile --config /etc/caddy/Caddyfile";

    public bool CaddyValidateSucceeds = true;

    public bool CaddyReloadSucceeds = true;

    public string CaddyCertEndDate = "notAfter=Jun 30 23:59:59 2027 GMT";

    // ---- firewall simulation ----
    public readonly HashSet<string> Ipv4Rules = new(StringComparer.Ordinal);

    public readonly HashSet<string> Ipv6Rules = new(StringComparer.Ordinal);

    public bool NetfilterSaveSucceeds = true;

    public string PersistedV4Rules = string.Empty;

    public string PersistedV6Rules = string.Empty;

    /// <summary>Raw output of the backend probe (default: iptables + netfilter-persistent only).</summary>
    public string FirewallProbeOutput = "UFW_ABSENT\nFIREWALLD_ABSENT\nNFT_ABSENT\n";

#pragma warning disable CS0067 // The fake exposes the event for API completeness.
    public event HostKeyConfirmationHandler? HostKeyConfirmationRequired;
#pragma warning restore CS0067

    public bool HostKeyWasConfirmedThisSession { get; private set; }

    public string? LastHostFingerprintSha256 { get; private set; } = "fingerprint-sha256";

    public bool IsConnected => Connected && !RefuseConnection;

    public string? ConnectedHost => IsConnected ? "203.0.113.10" : null;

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

        // ---- firewall simulation ----
        if (command.StartsWith("iptables ", StringComparison.Ordinal)
            || command.StartsWith("ip6tables ", StringComparison.Ordinal))
        {
            return InterpretIptables(command);
        }

        if (command.StartsWith("iptables-save", StringComparison.Ordinal)
            || command.StartsWith("ip6tables-save", StringComparison.Ordinal))
        {
            var ipv6 = command.StartsWith("ip6tables", StringComparison.Ordinal);
            var rules = ipv6 ? Ipv6Rules : Ipv4Rules;
            var text = string.Join("\n", rules.Select(r => $"-A INPUT {r}")) + "\n";
            return new RemoteCommandResult(0, text, string.Empty);
        }

        if (command.StartsWith("netfilter-persistent save", StringComparison.Ordinal))
        {
            if (!NetfilterSaveSucceeds)
            {
                return new RemoteCommandResult(1, "save failed", "error");
            }

            PersistedV4Rules = string.Join("\n", Ipv4Rules.Select(r => "-A INPUT " + r));
            PersistedV6Rules = string.Join("\n", Ipv6Rules.Select(r => "-A INPUT " + r));
            return new RemoteCommandResult(0, "saved rules.v4/rules.v6", string.Empty);
        }

        if (command.Contains("command -v ufw", StringComparison.Ordinal)
            || command.Contains("command -v firewall-cmd", StringComparison.Ordinal)
            || command.Contains("command -v nft", StringComparison.Ordinal)
            || command.Contains("command -v netfilter-persistent", StringComparison.Ordinal)
            || command.Contains("command -v iptables", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, FirewallProbeOutput, string.Empty);
        }

        if (command.StartsWith("cat /etc/iptables/rules.v4", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, PersistedV4Rules, string.Empty);
        }

        if (command.StartsWith("cat /etc/iptables/rules.v6", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, PersistedV6Rules, string.Empty);
        }

        // ---- Caddy simulation ----
        if (command.StartsWith("caddy version", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, CaddyVersionOutput, string.Empty);
        }

        if (command.StartsWith("systemctl cat caddy", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, CaddyUnitOutput, string.Empty);
        }

        if (command.StartsWith("caddy validate", StringComparison.Ordinal))
        {
            return CaddyValidateSucceeds
                ? new RemoteCommandResult(0, "Valid configuration", string.Empty)
                : new RemoteCommandResult(1, "syntax error in Caddyfile", "validate failed");
        }

        if (command.StartsWith("caddy reload", StringComparison.Ordinal))
        {
            return CaddyReloadSucceeds
                ? new RemoteCommandResult(0, "reloaded", string.Empty)
                : new RemoteCommandResult(1, "reload failed", "admin api unreachable");
        }

        if (command.Contains("openssl s_client", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, CaddyCertEndDate, string.Empty);
        }

        if (command.StartsWith("cp -f ", StringComparison.Ordinal))
        {
            var from = ExtractSingleQuoted(command, 2);
            var to = ExtractSingleQuoted(command, from.Length + 9);
            if (RemoteFiles.TryGetValue(from, out var content))
            {
                RemoteFiles[to] = content;
            }

            return ok;
        }

        if (command.StartsWith("ls -1 ", StringComparison.Ordinal))
        {
            var dir = ExtractSingleQuoted(command, 2);
            var files = RemoteFiles.Keys
                .Where(k => k.StartsWith(dir + "/", StringComparison.Ordinal))
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => k[(dir.Length + 1)..])
                .ToList();
            return new RemoteCommandResult(0, files.LastOrDefault() ?? string.Empty, string.Empty);
        }

        // ---- Sanaei / X-UI simulation ----
        if (command.StartsWith("x-ui version", StringComparison.Ordinal)
            || command.Contains("/usr/local/x-ui/x-ui version", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, PanelVersion, string.Empty);
        }

        if (command.StartsWith("dpkg-query", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, PanelVersion, string.Empty);
        }

        if (command.StartsWith("sqlite3", StringComparison.Ordinal))
        {
            return InterpretSqlite(command);
        }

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
            if (RemoteFiles.ContainsKey(path)
                || path == "/usr/local/x-ui/bin/xray-linux-amd64"
                || path == "/usr/local/x-ui/x-ui")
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

    private RemoteCommandResult InterpretSqlite(string rawCommand)
    {
        // Normalize the shell quote escaping (SafeCommand.Quote escapes
        // embedded single quotes as '\'') so the SQL parses uniformly.
        var command = rawCommand.Replace("'\\''", "'");
        var firstQuote = command.IndexOf('\'', StringComparison.Ordinal);
        var secondQuote = command.IndexOf('\'', firstQuote + 1);
        var db = command[(firstQuote + 1)..secondQuote];
        // The dot-command argument is wrapped in DOUBLE quotes by SafeCommand.
        var rest = command[(secondQuote + 1)..].Trim().Trim('"');

        if (rest.StartsWith(".backup", StringComparison.Ordinal))
        {
            var dest = ExtractSingleQuoted(rest, 1);
            SanaeiBackups[dest] = new Dictionary<string, string>(SanaeiSettings, StringComparer.Ordinal);
            return new RemoteCommandResult(0, string.Empty, string.Empty);
        }

        if (rest.StartsWith(".read", StringComparison.Ordinal))
        {
            var scriptPath = ExtractSingleQuoted(rest, 1);
            if (!RemoteFiles.TryGetValue(scriptPath, out var script))
            {
                return new RemoteCommandResult(1, string.Empty, "script not found");
            }

            ApplySqlScript(script);
            return new RemoteCommandResult(0, string.Empty, string.Empty);
        }

        // The SQL argument is one shell-quoted span; strip its outer quotes so
        // embedded quotes (key='xrayTemplateConfig') survive the parsing.
        var sql = rest.Length > 1 && rest[0] == '\'' && rest[^1] == '\''
            ? rest[1..^1]
            : rest;
        var json = command.Contains(" -json ", StringComparison.Ordinal);

        if (sql.Contains("FROM sqlite_master", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, "1", string.Empty);
        }

        if (sql.Contains("COUNT(*) FROM settings", StringComparison.Ordinal))
        {
            // COUNT WHERE key='xrayTemplateConfig'
            var key = ExtractSingleQuoted(sql, sql.IndexOf("key=", StringComparison.Ordinal));
            var count = SanaeiSettings.ContainsKey(key) ? 1 : 0;
            return new RemoteCommandResult(0, count.ToString(), string.Empty);
        }

        if (sql.StartsWith("SELECT value FROM settings", StringComparison.Ordinal))
        {
            var key = ExtractSingleQuoted(sql, sql.IndexOf("key=", StringComparison.Ordinal));
            var value = SanaeiBackups.TryGetValue(db, out var backup) && backup.TryGetValue(key, out var backedUp)
                ? backedUp
                : SanaeiSettings.TryGetValue(key, out var current) ? current : null;
            if (value is null)
            {
                return new RemoteCommandResult(0, json ? "[]" : string.Empty, string.Empty);
            }

            return new RemoteCommandResult(
                0, json ? "[{\"value\":" + JsonSerializer.Serialize(value) + "}]" : value, string.Empty);
        }

        if (sql.StartsWith("SELECT id, tag, port", StringComparison.Ordinal))
        {
            var rows = SanaeiBackups.ContainsKey(db) ? "[]" : SanaeiInboundJson;
            return new RemoteCommandResult(0, rows, string.Empty);
        }

        return new RemoteCommandResult(1, string.Empty, "unknown sqlite query");
    }

    /// <summary>Applies the UPDATE statements of an apply script to the fake settings table.</summary>
    private void ApplySqlScript(string script)
    {
        // The template JSON is multi-line, so statement parsing must span
        // lines (the real sqlite3 reads the whole script just fine).
        var matches = System.Text.RegularExpressions.Regex.Matches(
            script,
            @"UPDATE settings SET value='(.*)' WHERE key='([^']+)'",
            System.Text.RegularExpressions.RegexOptions.Singleline);

        foreach (var match in matches.Cast<System.Text.RegularExpressions.Match>())
        {
            var value = match.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal);
            var key = match.Groups[2].Value;
            SanaeiSettings[key] = value;

            // The panel regenerates its runtime config from the new template.
            if (SanaeiRegeneratesConfig && string.Equals(key, "xrayTemplateConfig", StringComparison.Ordinal))
            {
                RemoteFiles["/usr/local/x-ui/bin/config.json"] = value;
            }
        }
    }

    private RemoteCommandResult InterpretIptables(string command)
    {
        var ipv6 = command.StartsWith("ip6tables", StringComparison.Ordinal);
        var rules = ipv6 ? Ipv6Rules : Ipv4Rules;
        var chainIndex = command.IndexOf("'INPUT'", StringComparison.Ordinal);
        var afterChain = chainIndex + "'INPUT'".Length + 1;
        // Drop the trailing redirection (2>/dev/null etc.) — the rule spec
        // must compare equal against what -I stored.
        var spec = System.Text.RegularExpressions.Regex.Replace(
            command[afterChain..].Trim(),
            @"\s2>/[^\s]*$",
            string.Empty);

        if (command.Contains(" -C ", StringComparison.Ordinal))
        {
            return rules.Contains(spec)
                ? new RemoteCommandResult(0, string.Empty, string.Empty)
                : new RemoteCommandResult(1, string.Empty, "rule does not exist");
        }

        if (command.Contains(" -I ", StringComparison.Ordinal))
        {
            var parts = spec.Split(' ', 2); // strip the position token
            rules.Add(parts.Length > 1 ? parts[1] : spec);
            return new RemoteCommandResult(0, string.Empty, string.Empty);
        }

        if (command.Contains(" -D ", StringComparison.Ordinal))
        {
            rules.Remove(spec);
            return new RemoteCommandResult(0, string.Empty, string.Empty);
        }

        if (command.Contains(" -S ", StringComparison.Ordinal))
        {
            return new RemoteCommandResult(0, string.Join("\n", rules), string.Empty);
        }

        return new RemoteCommandResult(1, string.Empty, "unsupported iptables op");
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
        true, true, DateTime.UtcNow.AddDays(90), 90, true, true, "CN=203.0.113.10", "Let's Encrypt", "OK");

    public Task<CertificateReport> InspectAsync(CancellationToken ct) => Task.FromResult(Report);
}

public sealed class FakeEndToEndTester : IEndToEndTester
{
    public EndToEndResult Result { get; set; } = new()
    {
        Success = true,
        HttpCode = 302,
        RedirectLocation = "/internal-service/",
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

    public bool ApproveServiceRestart { get; set; } = true;

    public List<string> RestartConfirmations { get; } = new();

    public Task<bool> ConfirmServiceRestartAsync(string serviceName, string impact, CancellationToken ct)
    {
        RestartConfirmations.Add(serviceName);
        return Task.FromResult(ApproveServiceRestart);
    }

    public List<string> InboundSelectionRequests { get; } = new();

    /// <summary>When true, the simulated user aborts the inbound selection.</summary>
    public bool InboundChoiceAborts { get; set; }

    /// <summary>Picks the first enabled VLESS inbound (or keeps a valid current tag).</summary>
    public Task<string?> SelectInboundAsync(IReadOnlyList<SanaeiInboundInfo> inbounds, string? currentTag, CancellationToken ct)
    {
        InboundSelectionRequests.Add("requested");
        if (InboundChoiceAborts)
        {
            return Task.FromResult<string?>(null);
        }

        var currentValid = inbounds.FirstOrDefault(i =>
            string.Equals(i.Tag, currentTag, StringComparison.Ordinal) && i.Enable);
        if (currentValid is not null)
        {
            return Task.FromResult<string?>(currentValid.Tag);
        }

        var firstVless = inbounds.FirstOrDefault(i =>
            i.Enable && string.Equals(i.Protocol, "vless", StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<string?>(firstVless?.Tag);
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

        // Product defaults are intentionally EMPTY (privacy); the harness
        // supplies the generic documentation samples as its fixture values.
        var fixture = Settings.Current;
        fixture.Vps.Host = "203.0.113.10";
        fixture.Vps.PortalPort = 443;
        fixture.Vps.TlsCertificatePath = "/etc/ssl/officebridge/fullchain.pem";
        fixture.Vps.TlsPrivateKeyPath = "/etc/ssl/officebridge/privkey.pem";
        fixture.Bridge.TargetHost = "192.168.10.20";
        fixture.Bridge.TargetPort = 8080;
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

public sealed class FakeDnsResolver : IDnsResolver
{
    public IReadOnlyList<System.Net.IPAddress> Addresses { get; set; } =
        new[] { System.Net.IPAddress.Parse("203.0.113.10") };

    public Task<IReadOnlyList<System.Net.IPAddress>> ResolveAsync(string host, CancellationToken ct)
        => Task.FromResult(Addresses);
}

public sealed class FakeDomainCheckService : IDomainCheckService
{
    public DomainCheckReport Report { get; set; } = new(
        true,
        new[] { System.Net.IPAddress.Parse("203.0.113.10") },
        PointsAtVps: true,
        "رکوردهای دامنه: 203.0.113.10 — به VPS فعلی اشاره می‌کند.");

    public Task<DomainCheckReport> CheckAsync(CancellationToken ct) => Task.FromResult(Report);
}

/// <summary>Composes everything the integration pipeline needs against fakes.</summary>
public sealed class IntegrationTestHarness : IDisposable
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
    public readonly SanaeiService Sanaei;
    public readonly CaddyService Caddy;
    public readonly FirewallService Firewall;
    public readonly FakeDomainCheckService DomainCheck = new();
    public readonly IntegrationOrchestrator Orchestrator;

    public IntegrationTestHarness()
    {
        Root = Path.Combine(Path.GetTempPath(), "obm-itest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Paths = new TestPathProvider(Root);
        Settings = new SettingsService(Paths);

        var s = Settings.Current;
        s.Vps.Host = "203.0.113.10";
        s.Vps.TlsCertificatePath = "/etc/ssl/officebridge/fullchain.pem";
        s.Vps.TlsPrivateKeyPath = "/etc/ssl/officebridge/privkey.pem";
        s.Bridge.TargetHost = "192.168.10.20";
        s.Bridge.TargetPort = 8080;
        s.Integration.Mode = IntegrationMode.SanaeiIntegration;
        s.Integration.Domain = "office.example.com";
        s.Integration.SelectedInboundTag = "in-443-tcp";

        Secrets.SaveSecretAsync("ssh-password", "test", CancellationToken.None).GetAwaiter().GetResult();
        Configs = new XrayConfigService(Paths);
        Vps = new VpsDeploymentService(Ssh, Configs, Settings, Paths);
        Bridge = new FakeBridgeDeploymentService(Paths);
        Backups = new BackupService(Paths, Ssh, Vps, Bridge, Settings, Configs);
        Reports = new ReportService(Paths);
        Sanaei = new SanaeiService(Ssh, Settings, Paths);
        Caddy = new CaddyService(Ssh, Settings);
        Firewall = new FirewallService(Ssh, Settings);

        Orchestrator = new IntegrationOrchestrator(
            System, Ssh, Vps, Bridge, Configs, Certificates, Backups, E2E,
            Interaction, Reports, Settings, Secrets, Paths, TcpProbe,
            Sanaei, Caddy, Firewall, DomainCheck);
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
