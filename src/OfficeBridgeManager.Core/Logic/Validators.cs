using System.Net;
using System.Text.RegularExpressions;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>
/// Persian (fa) validation of every user-editable setting. The UI blocks
/// deployments while any error is present. Validation is mode-aware:
/// the dedicated portal needs its own TLS material, the Sanaei integration
/// needs a domain and a selected inbound.
/// </summary>
public static partial class Validators
{
    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex UsernameRegex();

    [GeneratedRegex(@"^[A-Za-z]:\\.*$")]
    private static partial Regex WindowsAbsoluteRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+$")]
    private static partial Regex HostNameRegex();

    [GeneratedRegex(@"^([A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?\.)+[A-Za-z]{2,24}$")]
    private static partial Regex DomainRegex();

    /// <summary>Returns user-facing error messages; empty when everything is valid.</summary>
    public static IReadOnlyList<string> ValidateSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var errors = new List<string>();
        var vps = settings.Vps;
        var bridge = settings.Bridge;

        if (string.IsNullOrWhiteSpace(vps.Host) || !IsValidHost(vps.Host))
        {
            errors.Add("آدرس VPS باید یک IP یا نام میزبان معتبر باشد.");
        }

        if (!IsValidPort(vps.SshPort))
        {
            errors.Add("پورت SSH باید بین ۱ تا ۶۵۵۳۵ باشد.");
        }

        if (!UsernameRegex().IsMatch(vps.SshUsername))
        {
            errors.Add("نام کاربری SSH فقط می‌تواند شامل حروف، رقم، نقطه، خط تیره و زیرخط باشد.");
        }

        if (vps.AuthMode == SshAuthMode.PrivateKey && string.IsNullOrWhiteSpace(vps.PrivateKeyPath))
        {
            errors.Add("در حالت احراز هویت با کلید، مسیر فایل کلید خصوصی الزامی است.");
        }

        if (!IsValidUnixAbsolutePath(vps.XrayBinaryPath))
        {
            errors.Add("مسیر باینری Xray روی VPS باید یک مسیر مطلق یونیکس باشد.");
        }

        if (settings.Integration.Mode == IntegrationMode.DedicatedPortal)
        {
            if (!IsValidPort(vps.PortalPort))
            {
                errors.Add("پورت عمومی Portal باید بین ۱ تا ۶۵۵۳۵ باشد.");
            }

            if (!IsValidPort(vps.LocalTunnelPort))
            {
                errors.Add("پورت لوکال Tunnel باید بین ۱ تا ۶۵۵۳۵ باشد.");
            }

            if (vps.PortalPort == vps.LocalTunnelPort)
            {
                errors.Add("پورت Portal و پورت Tunnel لوکال نباید برابر باشند.");
            }

            if (!IsValidUnixAbsolutePath(vps.TlsCertificatePath) || !IsValidUnixAbsolutePath(vps.TlsPrivateKeyPath))
            {
                errors.Add("مسیرهای گواهی TLS و کلید خصوصی Portal باید مسیرهای مطلق یونیکس باشند.");
            }
        }

        if (settings.Integration.Mode == IntegrationMode.SanaeiIntegration)
        {
            if (!IsValidDomain(settings.Integration.Domain))
            {
                errors.Add("دامنه عمومی معتبر لازم است (مثال مستندات: office.example.com).");
            }

            if (string.IsNullOrWhiteSpace(settings.Integration.SelectedInboundTag))
            {
                errors.Add("Inbound سنایی که کاربران فعلی استفاده می‌کنند باید انتخاب شود.");
            }
        }

        if (!IsValidHost(bridge.TargetHost) || !IPAddress.TryParse(bridge.TargetHost, out _))
        {
            errors.Add("IP سرویس داخلی باید یک آدرس IP معتبر باشد.");
        }

        if (!IsValidPort(bridge.TargetPort))
        {
            errors.Add("پورت سرویس داخلی باید بین ۱ تا ۶۵۵۳۵ باشد.");
        }

        if (string.IsNullOrWhiteSpace(bridge.V2RayNXrayPath) || !WindowsAbsoluteRegex().IsMatch(bridge.V2RayNXrayPath))
        {
            errors.Add("مسیر Xray ویندوز باید یک مسیر مطلق ویندوز (مانند C:\\…\\xray.exe) باشد.");
        }

        return errors;
    }

    public static bool IsValidPort(int port) => port is > 0 and <= 65535;

    /// <summary>Valid public domain (not an IP, not a bare TLD, RFC-friendly shape).</summary>
    public static bool IsValidDomain(string? domain)
    {
        return !string.IsNullOrWhiteSpace(domain)
            && domain.Length <= 253
            && !domain.Contains("://", StringComparison.Ordinal)
            && DomainRegex().IsMatch(domain.Trim())
            && !IPAddress.TryParse(domain, out _);
    }

    public static bool IsValidHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
        {
            return false;
        }

        return IPAddress.TryParse(host, out _) || HostNameRegex().IsMatch(host);
    }

    public static bool IsValidUnixAbsolutePath(string path)
    {
        return !string.IsNullOrWhiteSpace(path)
            && path.StartsWith("/", StringComparison.Ordinal)
            && !path.Contains("..", StringComparison.Ordinal)
            && !path.Contains('\n')
            && !path.Contains('\r');
    }

    public static bool IsValidWindowsAbsolutePath(string path)
    {
        return !string.IsNullOrWhiteSpace(path)
            && WindowsAbsoluteRegex().IsMatch(path)
            && !path.Contains("..", StringComparison.Ordinal);
    }
}
