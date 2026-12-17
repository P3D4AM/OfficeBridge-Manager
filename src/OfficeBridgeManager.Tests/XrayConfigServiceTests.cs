using Xunit;
using System.Text.Json.Nodes;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Infrastructure.Storage;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// The generated configs MUST mirror the proven Xray 26.x VLESS Reverse
/// layout, including the freedom firewall restriction to the CRM.
/// </summary>
public sealed class XrayConfigServiceTests : IDisposable
{
    private readonly TestPathProvider _paths;
    private readonly XrayConfigService _service;
    private readonly AppSettings _settings = new();

    public XrayConfigServiceTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-cfg-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
        _service = new XrayConfigService(_paths);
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

    private JsonObject Portal(Guid uuid)
        => JsonNode.Parse(_service.GeneratePortalConfig(_settings, uuid))!.AsObject();

    private JsonObject Bridge(Guid uuid)
        => JsonNode.Parse(_service.GenerateBridgeConfig(_settings, uuid))!.AsObject();

    [Fact]
    public void Portal_HasVlessPublicInbound_WithTlsAndReverseClient()
    {
        var portal = Portal(_settings.ProfileUuid);

        var inbounds = portal["inbounds"]!.AsArray();
        var vless = inbounds.Single(i => i!["protocol"]!.GetValue<string>() == "vless");

        Assert.Equal(0, (int)vless!["listen"]!.GetValue<string>().CompareTo("0.0.0.0"));
        Assert.Equal(2443, vless["port"]!.GetValue<int>());
        Assert.Equal("none", vless["settings"]!["decryption"]!.GetValue<string>());

        var client = vless["settings"]!["clients"]!.AsArray()[0]!.AsObject();
        Assert.Equal(_settings.ProfileUuid.ToString("d"), client["id"]!.GetValue<string>());
        Assert.Equal(WellKnown.ReverseOutTag, client["reverse"]!["tag"]!.GetValue<string>());

        var tls = vless["streamSettings"]!;
        Assert.Equal("tls", tls["security"]!.GetValue<string>());
        Assert.Equal("tcp", tls["network"]!.GetValue<string>());

        var cert = tls["tlsSettings"]!["certificates"]!.AsArray()[0]!.AsObject();
        // The stable symlinks must be referenced — renewals change the target only.
        Assert.Equal(WellKnown.DefaultTlsFullchain, cert["certificateFile"]!.GetValue<string>());
        Assert.Equal(WellKnown.DefaultTlsPrivateKey, cert["keyFile"]!.GetValue<string>());
    }

    [Fact]
    public void Portal_HasTunnelInbound_OnLoopbackOnly_WithTcpOnly()
    {
        var portal = Portal(_settings.ProfileUuid);

        var tunnel = portal["inbounds"]!.AsArray()
            .Single(i => i!["protocol"]!.GetValue<string>() == "tunnel");

        Assert.Equal("127.0.0.1", tunnel!["listen"]!.GetValue<string>());
        Assert.Equal(18080, tunnel["port"]!.GetValue<int>());
        Assert.Equal("tcp", tunnel["settings"]!["allowedNetwork"]!.GetValue<string>());
    }

    [Fact]
    public void Portal_RoutesTunnelInboundIntoTheReverseTag()
    {
        var portal = Portal(_settings.ProfileUuid);

        var rule = portal["routing"]!["rules"]!.AsArray()[0]!.AsObject();
        Assert.Equal(WellKnown.PortalTunnelInboundTag, rule["inboundTag"]!.AsArray()[0]!.GetValue<string>());
        Assert.Equal(WellKnown.ReverseOutTag, rule["outboundTag"]!.GetValue<string>());

        // Default outbound must stay a placeholder so unmatched traffic never leaks into the tunnel.
        var first = portal["outbounds"]!.AsArray()[0]!;
        Assert.Equal("freedom", first["protocol"]!.GetValue<string>());
    }

    [Fact]
    public void Bridge_UsesNewFlatVlessOutbound_WithoutLegacyVnext()
    {
        var bridge = Bridge(_settings.ProfileUuid);

        var vless = bridge["outbounds"]!.AsArray()
            .Single(o => o!["protocol"]!.GetValue<string>() == "vless");

        var settings = vless!["settings"]!.AsObject();
        Assert.Equal(WellKnown.DefaultVpsHost, settings["address"]!.GetValue<string>());
        Assert.Equal(2443, settings["port"]!.GetValue<int>());
        Assert.Equal(_settings.ProfileUuid.ToString("d"), settings["id"]!.GetValue<string>());
        Assert.Equal("none", settings["encryption"]!.GetValue<string>());
        Assert.Equal(WellKnown.ReverseInTag, settings["reverse"]!["tag"]!.GetValue<string>());

        var tlsSettings = vless["streamSettings"]!["tlsSettings"]!.AsObject();
        Assert.Equal(WellKnown.DefaultVpsHost, tlsSettings["serverName"]!.GetValue<string>());
        Assert.False(tlsSettings["allowInsecure"]!.GetValue<bool>());

        Assert.DoesNotContain("vnext", settings.ToJsonString());
    }

    [Fact]
    public void Bridge_FreedomIsRestrictedToTheCrmOnly()
    {
        var bridge = Bridge(_settings.ProfileUuid);

        var freedom = bridge["outbounds"]!.AsArray()
            .Single(o => o!["tag"]!.GetValue<string>() == WellKnown.ReverseDirectTag);

        var settings = freedom!["settings"]!.AsObject();
        Assert.Equal("192.168.1.220:800", settings["redirect"]!.GetValue<string>());

        var firewall = settings["firewall"]!.AsArray();
        var allow = firewall[0]!.AsObject();
        Assert.Equal("allow", allow["action"]!.GetValue<string>());
        Assert.Equal("tcp", allow["network"]!.GetValue<string>());
        Assert.Equal("192.168.1.220", allow["ip"]!.AsArray()[0]!.GetValue<string>());
        Assert.Equal("800", allow["port"]!.GetValue<string>());

        var block = firewall[1]!.AsObject();
        Assert.Equal("block", block["action"]!.GetValue<string>());
    }

    [Fact]
    public void Bridge_DefaultOutboundIsBlackhole_AndRoutingSendsReverseIntoFreedom()
    {
        var bridge = Bridge(_settings.ProfileUuid);

        Assert.Equal("blackhole", bridge["outbounds"]!.AsArray()[0]!["protocol"]!.GetValue<string>());

        var rule = bridge["routing"]!["rules"]!.AsArray()[0]!.AsObject();
        Assert.Equal(WellKnown.ReverseInTag, rule["inboundTag"]!.AsArray()[0]!.GetValue<string>());
        Assert.Equal(WellKnown.ReverseDirectTag, rule["outboundTag"]!.GetValue<string>());
    }

    [Fact]
    public void Uuid_IsIdenticalOnBothSides()
    {
        var uuid = Guid.NewGuid();
        var portal = Portal(uuid);
        var bridge = Bridge(uuid);

        var portalId = portal["inbounds"]!.AsArray()
            .Single(i => i!["protocol"]!.GetValue<string>() == "vless")!["settings"]!["clients"]!.AsArray()[0]!["id"]!
            .GetValue<string>();

        var bridgeId = bridge["outbounds"]!.AsArray()
            .Single(o => o!["protocol"]!.GetValue<string>() == "vless")!["settings"]!["id"]!.GetValue<string>();

        Assert.Equal(portalId, bridgeId);
    }

    [Fact]
    public void SystemdUnit_ReferencesOurServiceConfigAndBinary()
    {
        var unit = _service.GeneratePortalSystemdUnit(_settings);

        Assert.Contains(WellKnown.ManagedFileMarker, unit);
        Assert.Contains(WellKnown.RemotePortalConfigPath, unit);
        Assert.Contains(WellKnown.DefaultVpsXrayBinary, unit);
        Assert.Contains("Restart=on-failure", unit);
        Assert.DoesNotContain("x-ui.service", unit);
    }

    [Fact]
    public void BridgeTaskXml_BootsAsSystem_WithRestartOnFailure()
    {
        var xml = _service.GenerateBridgeTaskXml(
            @"C:\ProgramData\OfficeBridge\xray.exe",
            @"C:\ProgramData\OfficeBridge\office-bridge.json",
            @"C:\ProgramData\OfficeBridge");

        Assert.Contains("S-1-5-18", xml);
        Assert.Contains("BootTrigger", xml);
        Assert.Contains("RestartOnFailure", xml);
        Assert.Contains("office-bridge.json", xml);
        Assert.Contains("HighestAvailable", xml);
    }

    [Fact]
    public void OwnershipChecks_RecognizeOurFilesAndRejectForeignOnes()
    {
        var ourConfig = _service.GeneratePortalConfig(_settings, _settings.ProfileUuid);
        Assert.True(_service.LooksLikeManagedConfig(ourConfig));
        Assert.False(_service.LooksLikeManagedConfig("{ \"log\": {} }"));
        Assert.False(_service.LooksLikeManagedConfig(string.Empty));

        var ourUnit = _service.GeneratePortalSystemdUnit(_settings);
        Assert.True(_service.LooksLikeManagedUnit(ourUnit));

        var foreignUnit = """
                         [Unit]
                         Description=Something Else
                         [Service]
                         ExecStart=/bin/x
                         """;
        Assert.False(_service.LooksLikeManagedUnit(foreignUnit));
    }

    [Fact]
    public void BothConfigs_AreValidJson()
    {
        Assert.True(JsonNode.Parse(_service.GeneratePortalConfig(_settings, Guid.NewGuid())) is JsonObject);
        Assert.True(JsonNode.Parse(_service.GenerateBridgeConfig(_settings, Guid.NewGuid())) is JsonObject);
    }
}
