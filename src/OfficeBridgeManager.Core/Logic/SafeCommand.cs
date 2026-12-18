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

    public static string CopyFile(string source, string destination) => $"cp -f {Quote(source)} {Quote(destination)}";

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

    // ---- Sanaei / X-UI panel (read-only detection + sanctioned writes) -------

    /// <summary>
    /// Panel version through the panel CLI (PATH first, absolute fallback).
    /// Output is parsed downstream; absence is not an error.
    /// </summary>
    public static string SanaeiPanelVersion()
        => "x-ui version 2>/dev/null | head -n1 || /usr/local/x-ui/x-ui version 2>/dev/null | head -n1 || true";

    /// <summary>Dpkg-recorded version (last-resort detection source).</summary>
    public static string SanaeiDpkgVersion()
        => "dpkg-query -W -f='${Version}' x-ui 2>/dev/null || true";

    /// <summary>Read-only SQLite query returning JSON rows (sqlite ≥ 3.33).</summary>
    public static string SqliteJsonQuery(string dbPath, string sql)
        => $"sqlite3 -readonly -json {Quote(dbPath)} {Quote(sql)}";

    /// <summary>Read-only SQLite scalar query.</summary>
    public static string SqliteScalar(string dbPath, string sql)
        => $"sqlite3 -readonly {Quote(dbPath)} {Quote(sql)}";

    /// <summary>
    /// Online backup through the SQLite Backup API (WAL-safe) into our own
    /// backup directory — never a plain file copy of the live database.
    /// </summary>
    public static string SqliteBackup(string dbPath, string destinationPath)
        => $"sqlite3 {Quote(dbPath)} \".backup {Quote(destinationPath)}\"";

    /// <summary>
    /// Executes a SQL script (uploaded to our backup dir) against the panel
    /// database. The script itself carries BEGIN IMMEDIATE … COMMIT.
    /// </summary>
    public static string SqliteExecuteScript(string dbPath, string scriptPath)
        => $"sqlite3 {Quote(dbPath)} \".read {Quote(scriptPath)}\"";

    /// <summary>Existence + permissions of the panel service unit (read-only).</summary>
    public static string XuiServiceState()
        => "systemctl is-active x-ui 2>&1 || true; systemctl is-enabled x-ui 2>&1 || true";

    // ---- Caddy ------------------------------------------------------------------

    public static string CaddyVersion() => "caddy version 2>&1 || true";

    /// <summary>Locates the unit and its ExecStart (Caddyfile path discovery).</summary>
    public static string CaddyUnitDefinition() => "systemctl cat caddy 2>/dev/null | sed -n '1,40p'";

    public static string CaddyValidate(string caddyfilePath)
        => $"caddy validate --config {Quote(caddyfilePath)} --adapter caddyfile 2>&1";

    public static string CaddyReload(string caddyfilePath)
        => $"caddy reload --config {Quote(caddyfilePath)} --adapter caddyfile 2>&1";

    /// <summary>TLS certificate of the internal loopback listener (via openssl).</summary>
    public static string CaddyInternalCertEndDate(string domain, int port)
        => $"echo | openssl s_client -connect 127.0.0.1:{Port(port)} -servername {Quote(domain)} 2>/dev/null"
           + " | openssl x509 -noout -enddate 2>&1 || true";

    private static string Port(int port) => Math.Clamp(port, 1, 65535).ToString(System.Globalization.CultureInfo.InvariantCulture);

    // ---- Firewall ----------------------------------------------------------------

    /// <summary>Authoritative dump of the live IPv4 rules (for backup & compare).</summary>
    public static string IptablesSave(bool ipv6) => ipv6 ? "ip6tables-save 2>/dev/null || true" : "iptables-save 2>/dev/null || true";

    public static string IptablesListRules(bool ipv6, string chain)
        => (ipv6 ? "ip6tables" : "iptables") + $" -S {Quote(chain)} 2>&1";

    /// <summary>-C: exit code 0 means the exact rule already exists (idempotency probe).</summary>
    public static string IptablesCheckRule(bool ipv6, string chain, string ruleSpec)
        => (ipv6 ? "ip6tables" : "iptables") + $" -C {Quote(chain)} {ruleSpec} 2>/dev/null";

    public static string IptablesInsertRule(bool ipv6, string chain, int position, string ruleSpec)
        => (ipv6 ? "ip6tables" : "iptables") + $" -I {Quote(chain)} {Position(position)} {ruleSpec}";

    public static string IptablesDeleteRule(bool ipv6, string chain, string ruleSpec)
        => (ipv6 ? "ip6tables" : "iptables") + $" -D {Quote(chain)} {ruleSpec}";

    private static string Position(int position) => Math.Clamp(position, 1, 1000).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Persists the live rules with the distribution tool (rules.v4/rules.v6).</summary>
    public static string NetfilterPersistentSave() => "netfilter-persistent save 2>&1";

    public static string NetfilterPersistentReload() => "netfilter-persistent reload 2>&1";

    /// <summary>Reads the persisted rule files back (verification after save).</summary>
    public static string ReadPersistedRules(bool ipv6)
        => (ipv6 ? "cat /etc/iptables/rules.v6 2>/dev/null || true" : "cat /etc/iptables/rules.v4 2>/dev/null || true");

    // ---- firewall backend detection --------------------------------------------

    public static string FirewallBackendProbe()
        => "command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null || echo UFW_ABSENT; "
           + "command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state 2>/dev/null || echo FIREWALLD_ABSENT; "
           + "command -v nft >/dev/null 2>&1 && nft list tables 2>/dev/null | head -n 5 || echo NFT_ABSENT; "
           + "command -v netfilter-persistent >/dev/null 2>&1 || echo NETFILTER_PERSISTENT_ABSENT; "
           + "command -v iptables >/dev/null 2>&1 || echo IPTABLES_ABSENT; "
           + "command -v ip6tables >/dev/null 2>&1 || echo IP6TABLES_ABSENT";

    /// <summary>Whether the ufw/firewalld/nftables backends are actually ACTIVE (not merely installed).</summary>
    public static string FirewallActiveBackends()
        => "ufw status 2>/dev/null | head -n1; firewall-cmd --state 2>/dev/null; "
           + "nft list ruleset 2>/dev/null | head -n 1";
}
