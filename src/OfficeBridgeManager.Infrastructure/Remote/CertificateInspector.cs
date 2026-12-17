using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Infrastructure.Remote;

/// <summary>
/// Inspects the TLS certificate + private key on the VPS:
/// readability through the stable symlinks, expiry, SAN/IP coverage and
/// cert/key matching. The private key never leaves the VPS (hashes compared
/// remotely with openssl).
/// </summary>
public sealed class CertificateInspector : ICertificateInspector
{
    private readonly ISshService _ssh;
    private readonly ISettingsService _settings;

    public CertificateInspector(ISshService ssh, ISettingsService settings)
    {
        _ssh = ssh;
        _settings = settings;
    }

    public async Task<CertificateReport> InspectAsync(CancellationToken ct)
    {
        var s = _settings.Current;
        var details = new List<string>();

        var certOk = await IsRemoteReadableAsync(s.Vps.TlsCertificatePath, ct).ConfigureAwait(false);
        var keyOk = await IsRemoteReadableAsync(s.Vps.TlsPrivateKeyPath, ct).ConfigureAwait(false);
        details.Add($"خوانایی گواهی: {(certOk ? "OK" : "ناموفق")} — خوانایی کلید: {(keyOk ? "OK" : "ناموفق")}");

        DateTime? notAfter = null;
        string? subject = null;
        string? issuer = null;
        var containsHost = false;

        if (certOk)
        {
            try
            {
                var pem = await _ssh.ReadTextFileAsync(s.Vps.TlsCertificatePath, ct).ConfigureAwait(false);
                if (pem is not null)
                {
                    var certificate = ParseFirstCertificate(pem);
                    if (certificate is not null)
                    {
                        notAfter = new DateTime(certificate.NotAfter.Ticks, DateTimeKind.Local).ToUniversalTime();
                        subject = certificate.Subject;
                        issuer = certificate.Issuer;
                        containsHost = CertificateCoversHost(certificate, s.Vps.Host);
                    }
                    else
                    {
                        details.Add("گواهی قابل تجزیه نیست (PEEM نامعتبر).");
                    }
                }
            }
            catch (FormatException)
            {
                details.Add("محتوای فایل گواهی ساختار PEM معتبری ندارد.");
            }
        }

        var daysRemaining = notAfter.HasValue
            ? (int)Math.Floor((notAfter.Value - DateTime.UtcNow).TotalDays)
            : int.MinValue;

        var certHash = (await _ssh.RunCommandAsync(
            SafeCommand.CertPubkeyHash(s.Vps.TlsCertificatePath), ct).ConfigureAwait(false)).Output.Trim();
        var keyHash = (await _ssh.RunCommandAsync(
            SafeCommand.PrivateKeyPubkeyHash(s.Vps.TlsPrivateKeyPath), ct).ConfigureAwait(false)).Output.Trim();
        var keyMatches = certHash.Length == 64 && keyHash.Length == 64
            && string.Equals(certHash, keyHash, StringComparison.OrdinalIgnoreCase);
        details.Add($"تطابق کلید با گواهی: {(keyMatches ? "تایید شد" : "عدم تطابق")}");

        if (notAfter.HasValue)
        {
            details.Add($"اعتبار تا: {notAfter:u}");
        }

        return new CertificateReport(
            certOk,
            keyOk,
            notAfter,
            daysRemaining,
            containsHost,
            keyMatches,
            subject,
            issuer,
            string.Join(Environment.NewLine, details));
    }

    private async Task<bool> IsRemoteReadableAsync(string path, CancellationToken ct)
    {
        var result = await _ssh.RunCommandAsync(SafeCommand.IsReadable(path), ct).ConfigureAwait(false);
        return result.Output.Trim() == "OK";
    }

    private static X509Certificate2? ParseFirstCertificate(string pem)
    {
        const string begin = "-----BEGIN CERTIFICATE-----";
        const string end = "-----END CERTIFICATE-----";
        var beginIndex = pem.IndexOf(begin, StringComparison.Ordinal);
        var endIndex = pem.IndexOf(end, beginIndex >= 0 ? beginIndex : 0, StringComparison.Ordinal);
        if (beginIndex < 0 || endIndex < 0)
        {
            return null;
        }

        var block = pem[beginIndex..(endIndex + end.Length)];
        try
        {
            return X509Certificate2.CreateFromPem(block);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static bool CertificateCoversHost(X509Certificate2 certificate, string host)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            foreach (var san in certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>())
            {
                foreach (var ip in san.EnumerateIPAddresses())
                {
                    if (ip.Equals(address))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        foreach (var san in certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>())
        {
            foreach (var dns in san.EnumerateDnsNames())
            {
                if (string.Equals(dns, host, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
