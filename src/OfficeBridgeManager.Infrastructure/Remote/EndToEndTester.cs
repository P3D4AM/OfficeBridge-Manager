using System.Net.Security;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Infrastructure.Remote;

/// <summary>
/// End-to-end HTTP test executed ON the VPS (curl against the loopback tunnel
/// port). A 302 redirect from the internal service is the
/// documented success of this deployment. Failures are localized to the
/// failing chain component.
/// </summary>
public sealed partial class EndToEndTester : IEndToEndTester
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan AttemptDelay = TimeSpan.FromSeconds(4);

    private readonly ISshService _ssh;
    private readonly ISettingsService _settings;

    public EndToEndTester(ISshService ssh, ISettingsService settings)
    {
        _ssh = ssh;
        _settings = settings;
    }

    public async Task<EndToEndResult> TestViaPortalAsync(CancellationToken ct)
    {
        if (!_ssh.IsConnected)
        {
            return new EndToEndResult
            {
                Success = false,
                HttpCode = null,
                Detail = "اتصال SSH برقرار نیست؛ تست End-to-End روی VPS قابل اجرا نیست.",
                FailureComponent = TunnelFailureComponent.Unknown,
            };
        }

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var result = await _ssh.RunCommandAsync(
                SafeCommand.CurlStatus($"http://127.0.0.1:{_settings.Current.Vps.LocalTunnelPort}/", WellKnown.EndToEndTimeoutSeconds), ct).ConfigureAwait(false);
            var output = result.Output.Trim();

            var match = HttpStatusRegex().Match(output);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var code) && code > 0)
            {
                var location = match.Groups[2].Value.Trim();

                // Any HTTP answer coming back means the whole chain works;
                // a 302 is the documented optimum (generic rule — the exact
                // redirect location depends on the internal service).
                if (code == 302)
                {
                    return new EndToEndResult
                    {
                        Success = true,
                        HttpCode = code,
                        RedirectLocation = location,
                        Detail = $"پاسخ {code} با مقصد {location} — دقیقاً مطابق رفتار مورد انتظار سرویس داخلی.",
                    };
                }

                if (code is >= 200 and <= 599)
                {
                    return new EndToEndResult
                    {
                        Success = true,
                        HttpCode = code,
                        RedirectLocation = location,
                        Detail = $"پاسخ HTTP {code} از سرویس داخلی دریافت شد (زنجیره تونل کار می‌کند).",
                    };
                }
            }

            if (attempt < MaxAttempts)
            {
                await Task.Delay(AttemptDelay, ct).ConfigureAwait(false);
            }
        }

        // No HTTP answer: classify where the chain breaks.
        var component = await ClassifyFailureAsync(ct).ConfigureAwait(false);
        return new EndToEndResult
        {
            Success = false,
            HttpCode = null,
            Detail = "هیچ پاسخ HTTP از 127.0.0.1:" + _settings.Current.Vps.LocalTunnelPort
                + " دریافت نشد (پس از " + MaxAttempts + " تلاش)." + Environment.NewLine
                + ComponentDetail(component),
            FailureComponent = component,
        };
    }

    private async Task<TunnelFailureComponent> ClassifyFailureAsync(CancellationToken ct)
    {
        var s = _settings.Current;

        // 1. TCP reachability from Windows to the portal.
        using (var tcp = new TcpClient())
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                await tcp.ConnectAsync(s.Vps.Host, s.Vps.PortalPort, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return TunnelFailureComponent.Tcp;
            }
        }

        // 2. TLS handshake (certificate + serverName).
        try
        {
            using var tlsClient = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            await tlsClient.ConnectAsync(s.Vps.Host, s.Vps.PortalPort, timeoutCts.Token).ConfigureAwait(false);
            using var ssl = new SslStream(tlsClient.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = s.Vps.Host,
            }, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return TunnelFailureComponent.Tls;
        }

        // 3. VLESS authentication evidence in the portal journal.
        var journal = await _ssh.RunCommandAsync(
            SafeCommand.JournalTail(WellKnown.PortalServiceName, 120), ct).ConfigureAwait(false);
        var journalText = (journal.Output + journal.Error).ToLowerInvariant();
        if (journalText.Contains("invalid user") || journalText.Contains("authentication")
            || journalText.Contains("rejected") || journalText.Contains("unauthorized"))
        {
            return TunnelFailureComponent.Uuid;
        }

        // 4. CRM reachability from the bridge itself.
        using (var crm = new TcpClient())
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(4));
                await crm.ConnectAsync(s.Bridge.TargetHost, s.Bridge.TargetPort, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return TunnelFailureComponent.InternalServiceConnectivity;
            }
        }

        return TunnelFailureComponent.ReverseHandshake;
    }

    private static string ComponentDetail(TunnelFailureComponent component) => component switch
    {
        TunnelFailureComponent.Tcp => "بخش‌های مورد بررسی: اتصال TCP به VPS برقرار نشد — فایروال یا IP/پورت را بررسی کنید.",
        TunnelFailureComponent.Tls => "بخش‌های مورد بررسی: TLS ناموفق بود — گواهی سرور یا serverName (باید IP سرور باشد) را بررسی کنید.",
        TunnelFailureComponent.Uuid => "بخش‌های مورد بررسی: احراز هویت VLESS رد شد — UUID دو سمت باید یکسان باشد.",
        TunnelFailureComponent.ReverseHandshake => "بخش‌های مورد بررسی: Reverse Handshake برقرار نشد — Bridge به VPS متصل نشده یا tunnel معکوس ساخته نشده است.",
        TunnelFailureComponent.Routing => "بخش‌های مورد بررسی: مسیریابی ترافیک 18080 به reverse درست نیست.",
        TunnelFailureComponent.Firewall => "بخش‌های مورد بررسی: قوانین فایروال Xray دسترسی به CRM را نمی‌پذیرند.",
        TunnelFailureComponent.InternalServiceConnectivity => "بخش‌های مورد بررسی: Bridge به CRM در شبکه دفتر دسترسی ندارد.",
        _ => "بخش‌های مورد بررسی: نامشخص — صفحه تشخیص را اجرا کنید.",
    };

    [GeneratedRegex(@"^(\d{3})\|(.*)$", RegexOptions.Singleline)]
    private partial Regex HttpStatusRegex();
}
