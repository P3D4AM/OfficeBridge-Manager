namespace OfficeBridgeManager.Tests;

/// <summary>
/// A complete, GENERIC Sanaei / X-UI fixture (realistic 3x-ui shape, fake
/// values only): multiple inbounds with fake UUIDs, several outbounds, API
/// rules, private-IP protection rules, GeoIP/GeoSite rules, a generic inbound
/// rule and sniffing — everything a real panel carries. Used to prove that
/// the OfficeBridge merge touches ONLY its own additions.
/// </summary>
public static class SanaeiFixture
{
    public const string DefaultTemplate = """
        {
          "log": { "loglevel": "warning", "access": "none", "error": "" },
          "api": { "services": [ "HandlerService", "LoggerService", "StatsService" ], "tag": "api" },
          "outbounds": [
            { "tag": "direct", "protocol": "freedom", "settings": { "domainStrategy": "ForceIPv4" } },
            { "tag": "blocked", "protocol": "blackhole", "settings": {} },
            { "tag": "dns-out", "protocol": "dns" }
          ],
          "routing": {
            "domainStrategy": "IPIfNonMatch",
            "rules": [
              { "type": "field", "inboundTag": [ "api" ], "outboundTag": "api" },
              { "type": "field", "ip": [ "geoip:private" ], "outboundTag": "blocked" },
              { "type": "field", "ip": [ "geoip:cn", "ext:geoip_IR.dat:ir" ], "outboundTag": "blocked", "ruleTag": "Geo Blocking" },
              { "type": "field", "protocol": [ "bittorrent" ], "outboundTag": "blocked", "ruleTag": "Bittorrent Traffic" },
              { "type": "field", "inboundTag": [ "in-443-tcp" ], "outboundTag": "direct", "ruleTag": "Final Inbound" }
            ]
          },
          "policy": { "levels": { "0": { "statsUserDownlink": true } } }
        }
        """;

    /// <summary>inbound rows exactly as sqlite3 -json returns them.</summary>
    public const string DefaultInboundRows = """
        [
          { "id": 1, "tag": "api", "port": 62789, "protocol": "tunnel", "enable": true, "remark": "API", "settings": "{}" },
          { "id": 2, "tag": "in-443-tcp", "port": 443, "protocol": "vless", "enable": true, "remark": "Users main",
            "settings": "{\"clients\":[{\"id\":\"11111111-1111-1111-1111-111111111111\",\"email\":\"user-a\"},{\"id\":\"22222222-2222-2222-2222-222222222222\",\"email\":\"user-b\"}]}" },
          { "id": 3, "tag": "in-2053-tcp", "port": 2053, "protocol": "vless", "enable": true, "remark": "Users backup",
            "settings": "{\"clients\":[{\"id\":\"33333333-3333-3333-3333-333333333333\",\"email\":\"user-c\"}]}" },
          { "id": 4, "tag": "old-disabled", "port": 8443, "protocol": "trojan", "enable": false, "remark": "Retired",
            "settings": "{}" }
        ]
        """;
}
