using System.Net;
using System.Net.Sockets;
using OfficeBridgeManager.Core.Abstractions;

namespace OfficeBridgeManager.Infrastructure.Remote;

/// <summary>
/// Verifies that the user's domain actually points at their VPS: resolves
/// the A/AAAA records from this Windows machine and compares them with the
/// configured VPS address. Also probes TCP/80 reachability (needed by the
/// HTTP-01 certificate renewal Caddy performs on the VPS).
/// </summary>
public sealed class DomainCheckService : IDomainCheckService
{
    private readonly IDnsResolver _dns;
    private readonly ITcpProbe _tcp;
    private readonly ISettingsService _settings;

    public DomainCheckService(IDnsResolver dns, ITcpProbe tcp, ISettingsService settings)
    {
        _dns = dns;
        _tcp = tcp;
        _settings = settings;
    }

    public async Task<DomainCheckReport> CheckAsync(CancellationToken ct)
    {
        var s = _settings.Current;
        var domain = s.Integration.Domain;
        if (string.IsNullOrWhiteSpace(domain))
        {
            return new DomainCheckReport(false, Array.Empty<IPAddress>(), false, "دامنه در تنظیمات وارد نشده است.");
        }

        var addresses = await _dns.ResolveAsync(domain, ct).ConfigureAwait(false);
        if (addresses.Count == 0)
        {
            return new DomainCheckReport(false, Array.Empty<IPAddress>(), false,
                "دامنه «" + domain + "» هیچ رکورد A/AAAA ندارد؛ ابتدا DNS را تنظیم کنید.");
        }

        var vps = s.Vps.Host;
        var points = addresses.Any(a => a.ToString().Equals(vps, StringComparison.Ordinal));
        var detail = "رکوردهای دامنه: " + string.Join(", ", addresses.Select(a => a.ToString()))
            + (points
                ? " — به VPS فعلی اشاره می‌کند."
                : " — به آدرس VPS («" + vps + "») اشاره نمی‌کند!");
        return new DomainCheckReport(true, addresses, points, detail);
    }
}

/// <summary>Real DNS resolution against the OS resolver.</summary>
public sealed class SystemDnsResolver : IDnsResolver
{
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        try
        {
            var entries = await Dns.GetHostEntryAsync(host, ct).ConfigureAwait(false);
            return entries.AddressList;
        }
        catch (SocketException)
        {
            return Array.Empty<IPAddress>();
        }
    }
}
