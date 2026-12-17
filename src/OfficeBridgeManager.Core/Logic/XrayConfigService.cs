using System.Text.Json;
using System.Text.Json.Nodes;
using OfficeBridgeManager.Core.Abstractions;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>
/// Generates the proven VLESS Reverse configurations for both sides, exactly
/// matching Xray 26.x (new flat VLESS outbound layout, "tunnel" inbound,
/// freedom "firewall" restriction to the CRM destination).
/// </summary>
public sealed class XrayConfigService : IXrayConfigService
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
    };

    private readonly IPathProvider _paths;

    public XrayConfigService(IPathProvider paths)
    {
        _paths = paths;
    }

    /// <summary>
    /// Portal (VPS) — public VLESS+TLS inbound on the portal port and a
    /// loopback "tunnel" inbound that routes into the reverse connection.
    /// </summary>
    public string GeneratePortalConfig(AppSettings settings, Guid profileUuid)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var vps = settings.Vps;

        var root = new JsonObject
        {
            ["log"] = new JsonObject
            {
                ["loglevel"] = "warning",
                ["access"] = $"{WellKnown.RemoteLogDir}/access.log",
                ["error"] = $"{WellKnown.RemoteLogDir}/error.log",
            },
            ["inbounds"] = BuildPortalInbounds(vps, profileUuid),
            ["outbounds"] = new JsonArray
            {
                new JsonObject
                {
                    // Placeholder default so unmatched traffic never leaks into the tunnel.
                    ["tag"] = "default-out",
                    ["protocol"] = "freedom",
                },
            },
            ["routing"] = new JsonObject
            {
                ["domainStrategy"] = "AsIs",
                ["rules"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "field",
                        ["inboundTag"] = new JsonArray { WellKnown.PortalTunnelInboundTag },
                        ["outboundTag"] = WellKnown.ReverseOutTag,
                    },
                },
            },
        };

        return root.ToJsonString(Pretty) + "\n";
    }

    private static JsonArray BuildPortalInbounds(VpsSettings vps, Guid profileUuid)
    {
        var publicInbound = new JsonObject
        {
            ["tag"] = WellKnown.PortalVlessInboundTag,
            ["listen"] = "0.0.0.0",
            ["port"] = vps.PortalPort,
            ["protocol"] = "vless",
            ["settings"] = new JsonObject
            {
                ["decryption"] = "none",
                ["clients"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = profileUuid.ToString("d"),
                        ["email"] = WellKnown.DefaultBridgeClientEmail,
                        ["reverse"] = new JsonObject
                        {
                            ["tag"] = WellKnown.ReverseOutTag,
                        },
                    },
                },
            },
            ["streamSettings"] = new JsonObject
            {
                ["network"] = "tcp",
                ["security"] = "tls",
                ["tlsSettings"] = new JsonObject
                {
                    ["certificates"] = new JsonArray
                    {
                        new JsonObject
                        {
                            // Always reference the stable symlinks — renewals change the target only.
                            ["certificateFile"] = vps.TlsCertificatePath,
                            ["keyFile"] = vps.TlsPrivateKeyPath,
                        },
                    },
                },
            },
        };

        var tunnelInbound = new JsonObject
        {
            ["tag"] = WellKnown.PortalTunnelInboundTag,
            ["listen"] = "127.0.0.1",
            ["port"] = vps.LocalTunnelPort,
            ["protocol"] = "tunnel",
            ["settings"] = new JsonObject
            {
                ["allowedNetwork"] = "tcp",
            },
        };

        return new JsonArray
        {
            publicInbound,
            tunnelInbound,
        };
    }

    /// <summary>
    /// Bridge (Windows) — VLESS reverse outbound towards the portal and a
    /// dedicated freedom outbound whose firewall allows ONLY the CRM
    /// IP:port over TCP and blocks everything else.
    /// </summary>
    public string GenerateBridgeConfig(AppSettings settings, Guid profileUuid)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var vps = settings.Vps;
        var bridge = settings.Bridge;

        var root = new JsonObject
        {
            ["log"] = new JsonObject
            {
                ["loglevel"] = "warning",
                ["access"] = _paths.XrayAccessLogPath,
                ["error"] = _paths.XrayErrorLogPath,
            },
            ["outbounds"] = BuildBridgeOutbounds(vps, bridge, profileUuid),
            ["routing"] = new JsonObject
            {
                ["domainStrategy"] = "AsIs",
                ["rules"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "field",
                        ["inboundTag"] = new JsonArray { WellKnown.ReverseInTag },
                        ["outboundTag"] = WellKnown.ReverseDirectTag,
                    },
                },
            },
        };

        return root.ToJsonString(Pretty) + "\n";
    }

    private static JsonArray BuildBridgeOutbounds(VpsSettings vps, BridgeSettings bridge, Guid profileUuid)
    {
        // Blackhole as the default outbound: nothing leaves the bridge except
        // the reverse traffic explicitly routed to "reverse-direct".
        var blockAll = new JsonObject
        {
            ["tag"] = "blocked",
            ["protocol"] = "blackhole",
        };

        var reverseDirect = new JsonObject
        {
            ["tag"] = WellKnown.ReverseDirectTag,
            ["protocol"] = "freedom",
            ["settings"] = new JsonObject
            {
                ["redirect"] = $"{bridge.CrmHost}:{bridge.CrmPort}",
                ["firewall"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["action"] = "allow",
                        ["network"] = "tcp",
                        ["ip"] = new JsonArray { bridge.CrmHost },
                        ["port"] = bridge.CrmPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    },
                    new JsonObject
                    {
                        ["action"] = "block",
                    },
                },
            },
        };

        var portalOutbound = new JsonObject
        {
            ["tag"] = "portal-out",
            ["protocol"] = "vless",
            ["settings"] = new JsonObject
            {
                ["address"] = vps.Host,
                ["port"] = vps.PortalPort,
                ["id"] = profileUuid.ToString("d"),
                ["encryption"] = "none",
                ["reverse"] = new JsonObject
                {
                    ["tag"] = WellKnown.ReverseInTag,
                },
            },
            ["streamSettings"] = new JsonObject
            {
                ["network"] = "tcp",
                ["security"] = "tls",
                ["tlsSettings"] = new JsonObject
                {
                    ["serverName"] = vps.Host,
                    ["allowInsecure"] = false,
                },
            },
        };

        return new JsonArray
        {
            blockAll,
            reverseDirect,
            portalOutbound,
        };
    }

    public string GeneratePortalSystemdUnit(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // The xray binary belongs to x-ui and is used strictly read-only.
        return $"""
                # {WellKnown.ManagedFileMarker} — managed unit; do not edit manually.
                [Unit]
                Description=OfficeBridge Xray Office Portal
                Documentation=https://github.com/P3D4AM/OfficeBridge-Manager
                After=network-online.target
                Wants=network-online.target

                [Service]
                Type=simple
                ExecStart={settings.Vps.XrayBinaryPath} run -c {WellKnown.RemotePortalConfigPath}
                Restart=on-failure
                RestartSec=3
                LimitNOFILE=65535

                [Install]
                WantedBy=multi-user.target

                """;
    }

    public string GenerateBridgeTaskXml(string xrayPath, string configPath, string workingDirectory)
    {
        // XML uses UTF-16 when written to disk; content itself is ASCII.
        return $$"""
                 <?xml version="1.0" encoding="UTF-16"?>
                 <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                   <RegistrationInfo>
                     <Description>{{WellKnown.ManagedFileMarker}} — Xray office bridge, runs at startup as SYSTEM, independent of v2rayN.</Description>
                     <URI>\{{WellKnown.BridgeTaskName}}\</URI>
                   </RegistrationInfo>
                   <Triggers>
                     <BootTrigger>
                       <Enabled>true</Enabled>
                     </BootTrigger>
                   </Triggers>
                   <Principals>
                     <Principal id="SystemPrincipal">
                       <UserId>S-1-5-18</UserId>
                       <RunLevel>HighestAvailable</RunLevel>
                     </Principal>
                   </Principals>
                   <Settings>
                     <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                     <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                     <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                     <AllowHardTerminate>true</AllowHardTerminate>
                     <StartWhenAvailable>true</StartWhenAvailable>
                     <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                     <AllowStartOnDemand>true</AllowStartOnDemand>
                     <Enabled>true</Enabled>
                     <Hidden>false</Hidden>
                     <RunOnlyIfIdle>false</RunOnlyIfIdle>
                     <WakeToRun>false</WakeToRun>
                     <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                     <Priority>7</Priority>
                     <RestartOnFailure>
                       <Interval>PT1M</Interval>
                       <Count>10</Count>
                     </RestartOnFailure>
                   </Settings>
                   <Actions Context="Author">
                     <Exec>
                       <Command>{{XmlEscape(xrayPath)}}</Command>
                       <Arguments>run -c "{{XmlEscape(configPath)}}"</Arguments>
                       <WorkingDirectory>{{XmlEscape(workingDirectory)}}</WorkingDirectory>
                     </Exec>
                   </Actions>
                 </Task>
                 """;
    }

    private static string XmlEscape(string value) => value
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal);

    /// <summary>Only replace a systemd unit that OfficeBridge itself placed.</summary>
    public bool LooksLikeManagedUnit(string unitContent)
    {
        if (string.IsNullOrWhiteSpace(unitContent))
        {
            return false;
        }

        // Identity = our marker + our config path referenced in ExecStart.
        // (The unit file never contains its own service name.)
        return unitContent.Contains(WellKnown.ManagedFileMarker, StringComparison.Ordinal)
            && unitContent.Contains(WellKnown.RemotePortalConfigPath, StringComparison.Ordinal);
    }

    /// <summary>Only replace a portal.json that carries our exact structure.</summary>
    public bool LooksLikeManagedConfig(string configContent)
    {
        if (string.IsNullOrWhiteSpace(configContent))
        {
            return false;
        }

        try
        {
            var node = JsonNode.Parse(configContent);
            if (node is not JsonObject root)
            {
                return false;
            }

            var inbounds = root["inbounds"]?.AsArray();
            var hasVless = inbounds?.Any(i =>
                string.Equals(i?["protocol"]?.GetValue<string>(), "vless", StringComparison.Ordinal)
                && i?["settings"]?["clients"] is JsonArray) == true;
            var hasTunnel = inbounds?.Any(i =>
                string.Equals(i?["protocol"]?.GetValue<string>(), "tunnel", StringComparison.Ordinal)) == true;

            return hasVless == true && hasTunnel == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
