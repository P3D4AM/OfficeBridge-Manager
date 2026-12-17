namespace OfficeBridgeManager.Core.Logic;

/// <summary>
/// Single source of truth for every remote shell command.
/// User-controlled values are ALWAYS single-quoted with proper escaping —
/// string concatenation of raw user input into shell commands is forbidden.
/// </summary>
public static class SafeCommand
{
    /// <summary>POSIX-safe single quoting: wraps the value in ' … ' with internal escaping.</summary>
    public static string Quote(string? value)
    {
        value ??= string.Empty;
        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    // ---- file inspection ------------------------------------------------

    public static string FileExists(string path) => $"test -e {Quote(path)} && printf 'EXISTS' || true";

    public static string ReadFile(string path) => $"cat {Quote(path)}";

    public static string IsReadable(string path) => $"test -r {Quote(path)} && printf 'OK' || printf 'NO'";

    // ---- system ----------------------------------------------------------

    public static string OsRelease()
        => ". /etc/os-release 2>/dev/null; printf '%s|%s|%s|%s\\n' \"$ID\" \"$VERSION_ID\" \"$PRETTY_NAME\" \"$(uname -sr)\"";

    public static string Kernel() => "uname -sr";

    public static string RootCheck() => "printf '%s' \"$(id -u)\"";

    public static string ToolCheck(string tool) => $"command -v {Quote(tool)} 2>/dev/null || true";

    public static string SystemdRunning() => "test -d /run/systemd/system && printf 'YES' || printf 'NO'";

    // ---- xray -------------------------------------------------------------

    public static string XrayVersion(string binaryPath) => $"{Quote(binaryPath)} version 2>&1";

    /// <summary>xray run -test — exit code 0 means the config is valid.</summary>
    public static string ValidateConfig(string binaryPath, string configPath)
        => $"{Quote(binaryPath)} run -test -c {Quote(configPath)} 2>&1";

    // ---- ports ------------------------------------------------------------

    public static string ListeningPorts() => "ss -H -ltnp 2>/dev/null || ss -H -ltn 2>/dev/null || netstat -ltn 2>/dev/null || true";

    // ---- systemd service --------------------------------------------------

    public static string SystemctlIsActive(string service) => $"systemctl is-active {Quote(service)} 2>&1 || true";

    public static string SystemctlIsEnabled(string service) => $"systemctl is-enabled {Quote(service)} 2>&1 || true";

    public static string SystemctlAction(string service, string action)
        => $"systemctl {action} {Quote(service)} 2>&1";

    public static string SystemctlMainPid(string service)
        => $"systemctl show {Quote(service)} --property=MainPID --value 2>/dev/null";

    public static string SystemctlStatusBrief(string service)
        => $"systemctl status {Quote(service)} --no-pager -n 0 2>&1 | sed -n '1,6p'";

    public static string JournalTail(string service, int lines)
        => $"journalctl -u {Quote(service)} -n {Math.Clamp(lines, 1, 200)} --no-pager -o cat 2>&1 | tail -n 60";

    public static string DaemonReload() => "systemctl daemon-reload";

    // ---- filesystem ---------------------------------------------------------

    public static string MkdirP(string dir) => $"mkdir -p {Quote(dir)}";

    public static string MoveAtomic(string source, string destination) => $"mv -f {Quote(source)} {Quote(destination)}";

    public static string Chmod(string mode, string path) => $"chmod {Mode(mode)} {Quote(path)}";

    private static string Mode(string mode)
    {
        foreach (var c in mode)
        {
            if (c is < '0' or > '7')
            {
                throw new ArgumentException("File mode must be octal digits.", nameof(mode));
            }
        }

        return mode;
    }

    public static string RemoveFile(string path) => $"rm -f {Quote(path)}";

    /// <summary>Removes the directory only when it is empty (no foreign files inside).</summary>
    public static string TryRemoveEmptyDir(string dir)
        => $"rmdir {Quote(dir)} 2>/dev/null || true";

    // ---- TLS (openssl) -------------------------------------------------------

    public static string CertEndDate(string certificatePath)
        => $"openssl x509 -in {Quote(certificatePath)} -noout -enddate 2>&1";

    public static string CertPubkeyHash(string certificatePath)
        => $"openssl x509 -in {Quote(certificatePath)} -noout -pubkey 2>/dev/null | openssl sha256 2>/dev/null | awk '{{print $NF}}'";

    public static string PrivateKeyPubkeyHash(string keyPath)
        => $"openssl pkey -in {Quote(keyPath)} -pubout 2>/dev/null | openssl sha256 2>/dev/null | awk '{{print $NF}}'";

    // ---- end-to-end -----------------------------------------------------------

    /// <summary>curl must be present on the VPS (Debian default).</summary>
    public static string CurlStatus(string url, int timeoutSeconds)
        => $"curl -sS -o /dev/null -w '%{{http_code}}|%{{redirect_url}}' --max-time {Timeout(timeoutSeconds)} {Quote(url)} 2>&1";

    private static string Timeout(int seconds) => Math.Clamp(seconds, 1, 120).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
