using System.Security.Cryptography;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Models;
using Renci.SshNet;
using Renci.SshNet.Common;
using Serilog;

namespace OfficeBridgeManager.Infrastructure.Ssh;

/// <summary>
/// SSH.NET-based transport with strict host-key verification:
/// unknown keys require explicit user approval, changed keys are rejected.
/// No remote command is built from unescaped user input — see SafeCommand.
/// </summary>
public sealed class SshService : ISshService
{
    private readonly object _gate = new();

    private SshClient? _ssh;
    private SftpClient? _sftp;
    private bool _rejectedByUser;
    private bool _changedHostKey;

    public event HostKeyConfirmationHandler? HostKeyConfirmationRequired;

    public bool HostKeyWasConfirmedThisSession { get; private set; }

    public string? LastHostFingerprintSha256 { get; private set; }

    public bool IsConnected
    {
        get
        {
            lock (_gate)
            {
                return _ssh is { IsConnected: true };
            }
        }
    }

    public string? ConnectedHost
    {
        get
        {
            lock (_gate)
            {
                return _ssh is { IsConnected: true } ? _ssh.ConnectionInfo.Host : null;
            }
        }
    }

    public async Task ConnectAsync(SshConnectOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        Disconnect();

        AuthenticationMethod auth;
        if (options.AuthMode == SshAuthMode.PrivateKey)
        {
            if (string.IsNullOrWhiteSpace(options.PrivateKeyPath) || !File.Exists(options.PrivateKeyPath))
            {
                throw new FileNotFoundException("فایل کلید خصوصی SSH یافت نشد: " + options.PrivateKeyPath);
            }

            PrivateKeyFile keyFile;
            try
            {
                keyFile = new PrivateKeyFile(options.PrivateKeyPath, options.PrivateKeyPassphrase ?? string.Empty);
            }
            catch (SshException ex)
            {
                throw new InvalidOperationException("کلید خصوصی SSH قابل خواندن نیست یا passphrase آن نادرست است: " + ex.Message, ex);
            }

            auth = new PrivateKeyAuthenticationMethod(options.Username, keyFile);
        }
        else
        {
            if (string.IsNullOrEmpty(options.Password))
            {
                throw new InvalidOperationException("رمز عبور SSH تنظیم نشده است؛ آن را در صفحه تنظیمات وارد کنید.");
            }

            auth = new PasswordAuthenticationMethod(options.Username, options.Password);
        }

        var connectionInfo = new ConnectionInfo(options.Host, options.Port, options.Username, auth)
        {
            Timeout = TimeSpan.FromSeconds(20),
        };

        _rejectedByUser = false;
        _changedHostKey = false;
        HostKeyWasConfirmedThisSession = false;

        // The trusted fingerprint evolves during a connect: starts with the stored
        // one; a user-accepted new key immediately becomes trusted for the SFTP
        // session that connects right after the SSH session.
        string? trustedFingerprint = options.ExpectedHostFingerprintSha256;

        void VerifyHostKey(object? sender, HostKeyEventArgs e)
        {
            var sha256 = Convert.ToBase64String(SHA256.HashData(e.HostKey));
            LastHostFingerprintSha256 = sha256;

            if (trustedFingerprint is null)
            {
                var info = new HostKeyFingerprintInfo(
                    e.HostKeyName ?? "unknown",
                    EstimateKeyBits(e.HostKeyName ?? string.Empty, e.HostKey.Length),
                    sha256,
                    Convert.ToHexString(SHA256.HashData(e.HostKey)),
                    ToHexMd5(MD5.HashData(e.HostKey)));

                var decision = HostKeyConfirmationRequired is null
                    ? HostKeyDecision.Reject
                    : HostKeyConfirmationRequired(info, ct).GetAwaiter().GetResult();

                if (decision == HostKeyDecision.AcceptAndStore)
                {
                    trustedFingerprint = sha256;
                    HostKeyWasConfirmedThisSession = true;
                    e.CanTrust = true;
                }
                else
                {
                    _rejectedByUser = true;
                    e.CanTrust = false;
                }

                return;
            }

            if (string.Equals(trustedFingerprint, sha256, StringComparison.Ordinal))
            {
                e.CanTrust = true;
                return;
            }

            _changedHostKey = true;
            e.CanTrust = false;
        }

        lock (_gate)
        {
            _ssh = new SshClient(connectionInfo);
            _sftp = new SftpClient(connectionInfo);
            _ssh.HostKeyReceived += VerifyHostKey;
            _sftp.HostKeyReceived += VerifyHostKey;
        }

        try
        {
            await Task.Run(() =>
            {
                _ssh.Connect();
                _sftp.Connect();
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SshConnectionException or SshAuthenticationException or SshException or System.Net.Sockets.SocketException or ObjectDisposedException or OperationCanceledException)
        {
            if (_rejectedByUser)
            {
                throw new HostKeyRejectedException("کلید میزبان ناشناخته توسط شما رد شد؛ اتصال برقرار نشد.");
            }

            if (_changedHostKey)
            {
                throw new HostKeyChangedException(
                    "اثر انگشت جدید: " + LastHostFingerprintSha256 + " — با مقدار ذخیره‌شده مغایر است.");
            }

            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new InvalidOperationException(
                "اتصال SSH به " + options.Host + ":" + options.Port + " برقرار نشد — IP/پورت، فایروال و اعتبارنامه‌ها را بررسی کنید.",
                ex is SshAuthenticationException authEx
                    ? new Exception("احراز هویت SSH ناموفق بود: " + authEx.Message)
                    : ex);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "SSH connect failure");
            throw;
        }
        finally
        {
            if (!IsConnected)
            {
                CleanupClients();
            }
        }

        Log.Information("SSH session established to {Host}:{Port}", options.Host, options.Port);
    }

    public void Disconnect()
    {
        lock (_gate)
        {
            CleanupClients();
        }
    }

    public async Task<RemoteCommandResult> RunCommandAsync(string command, CancellationToken ct)
    {
        SshClient client;
        lock (_gate)
        {
            client = _ssh ?? throw new InvalidOperationException("اتصال SSH برقرار نیست.");
            if (!client.IsConnected)
            {
                throw new InvalidOperationException("اتصال SSH قطع شده است؛ دوباره متصل شوید.");
            }
        }

        return await Task.Run(() =>
        {
            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = TimeSpan.FromSeconds(90);
            var output = cmd.Execute();
            return new RemoteCommandResult(
                (int)(cmd.ExitStatus ?? 0),
                output ?? string.Empty,
                cmd.Error ?? string.Empty);
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> FileExistsAsync(string remotePath, CancellationToken ct)
    {
        SftpClient sftp = TakeSftp();
        return await Task.Run(() => sftp.Exists(remotePath), ct).ConfigureAwait(false);
    }

    public async Task<string?> ReadTextFileAsync(string remotePath, CancellationToken ct)
    {
        SftpClient sftp = TakeSftp();
        return await Task.Run<string?>(() =>
        {
            if (!sftp.Exists(remotePath))
            {
                return null;
            }

            using var stream = sftp.OpenRead(remotePath);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: false);
            return reader.ReadToEnd();
        }, ct).ConfigureAwait(false);
    }

    public async Task WriteTextFileAsync(string remotePath, string content, CancellationToken ct)
    {
        SftpClient sftp = TakeSftp();
        await Task.Run(() =>
        {
            using var stream = sftp.Open(remotePath, FileMode.Create, FileAccess.Write);
            using var writer = new StreamWriter(stream, System.Text.Encoding.UTF8);
            writer.Write(content);
        }, ct).ConfigureAwait(false);
    }

    public async Task DownloadFileAsync(string remotePath, string localDestinationPath, CancellationToken ct)
    {
        SftpClient sftp = TakeSftp();
        await Task.Run(() =>
        {
            var dir = Path.GetDirectoryName(localDestinationPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var target = File.Open(localDestinationPath, FileMode.Create, FileAccess.Write);
            sftp.DownloadFile(remotePath, target);
        }, ct).ConfigureAwait(false);
    }

    public void Dispose() => Disconnect();

    private SftpClient TakeSftp()
    {
        lock (_gate)
        {
            if (_sftp is not { IsConnected: true })
            {
                throw new InvalidOperationException("اتصال SFTP برقرار نیست؛ ابتدا اتصال SSH را برقرار کنید.");
            }

            return _sftp;
        }
    }

    private void CleanupClients()
    {
        try
        {
            if (_sftp is not null)
            {
                _sftp.Disconnect();
                _sftp.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "SFTP cleanup");
        }
        finally
        {
            _sftp = null;
        }

        try
        {
            if (_ssh is not null)
            {
                if (_ssh.IsConnected)
                {
                    _ssh.Disconnect();
                }

                _ssh.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "SSH cleanup");
        }
        finally
        {
            _ssh = null;
        }
    }

    private static string ToHexMd5(byte[] fingerprint) => Convert.ToHexString(fingerprint).ToLowerInvariant();

    private static int EstimateKeyBits(string algorithm, int blobBytes)
    {
        if (algorithm.Contains("rsa", StringComparison.OrdinalIgnoreCase))
        {
            return Math.Max(1024, ((blobBytes - 20) * 8) / 1_024 * 1_024);
        }

        return blobBytes * 8;
    }
}
