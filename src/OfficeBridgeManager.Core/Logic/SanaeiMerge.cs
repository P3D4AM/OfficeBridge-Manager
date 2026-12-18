using System.Text.Json;
using System.Text.Json.Nodes;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Core.Logic;

/// <summary>
/// Pure, side-effect-free merge of the OfficeBridge pieces into the xray
/// template stored in the Sanaei / X-UI database (xrayTemplateConfig).
///
/// Guarantees:
///  - Only the office-crm outbound and one routing rule are ever added.
///  - Everything else — other outbounds, rules, users, credentials, UUIDs,
///    sniffing, transports, TLS — is preserved byte-for-byte.
///  - Idempotent: a rerun over an already-merged template changes nothing.
///  - A different existing outbound/rule with our tag is a CONFLICT, never
///    silently overwritten.
///  - The routing rule is inserted after the API / private-protection rules
///    and before the generic GeoIP/GeoSite / final rules.
/// </summary>
public static class SanaeiMerge
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    /// <summary>Builds the reference office-crm freedom outbound.</summary>
    public static JsonObject BuildOutbound(string tag, int internalHttpsPort)
    {
        var loopback = "127.0.0.1";
        return new JsonObject
        {
            ["tag"] = tag,
            ["protocol"] = "freedom",
            ["settings"] = new JsonObject
            {
                ["redirect"] = $"{loopback}:{internalHttpsPort}",
                ["finalRules"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["action"] = "allow",
                        ["network"] = "tcp",
                        ["ip"] = new JsonArray { loopback },
                        ["port"] = internalHttpsPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    },
                    new JsonObject
                    {
                        ["action"] = "block",
                    },
                },
            },
        };
    }

    /// <summary>Builds the routing rule that feeds the office-crm outbound.</summary>
    public static JsonObject BuildRoutingRule(string outboundTag, string selectedInboundTag, string domain)
    {
        return new JsonObject
        {
            ["type"] = "field",
            ["inboundTag"] = new JsonArray { selectedInboundTag },
            ["domain"] = new JsonArray { $"full:{domain}" },
            ["outboundTag"] = outboundTag,
        };
    }

    /// <summary>Merges into the given template; see the class doc for the guarantees.</summary>
    public static SanaeiMergePlan Merge(
        string templateJson,
        string selectedInboundTag,
        string domain,
        int internalHttpsPort,
        string? outboundTag = null)
    {
        if (string.IsNullOrWhiteSpace(templateJson))
        {
            return SanaeiMergePlan.ConflictAbort("قالب Xray دریافتی از پنل خالی است.", templateJson ?? string.Empty);
        }

        if (string.IsNullOrWhiteSpace(selectedInboundTag))
        {
            return SanaeiMergePlan.ConflictAbort("Inbound انتخاب‌شده مشخص نیست.", templateJson);
        }

        if (string.IsNullOrWhiteSpace(domain))
        {
            return SanaeiMergePlan.ConflictAbort("دامنه برای قانون مسیریابی مشخص نیست.", templateJson);
        }

        JsonObject root;
        try
        {
            if (JsonNode.Parse(templateJson) is not JsonObject parsed)
            {
                return SanaeiMergePlan.ConflictAbort("قالب Xray پنل ساختار JSON شیء ندارد.", templateJson);
            }

            root = parsed.DeepClone().AsObject();
        }
        catch (JsonException ex)
        {
            return SanaeiMergePlan.ConflictAbort("قالب Xray پنل قابل تجزیه نیست: " + ex.Message, templateJson);
        }

        var tag = outboundTag ?? WellKnown.SanaeiOutboundTag;
        var changes = new List<string>();
        var ourOutbound = BuildOutbound(tag, internalHttpsPort);
        var ourRule = BuildRoutingRule(tag, selectedInboundTag, domain);

        // ---------------- outbounds ----------------
        if (root["outbounds"] is not JsonArray outbounds)
        {
            outbounds = new JsonArray();
            root["outbounds"] = outbounds;
        }

        var existingOutbound = outbounds.OfType<JsonObject>()
            .FirstOrDefault(o => string.Equals(o["tag"]?.GetValue<string>(), tag, StringComparison.Ordinal));

        var outboundChanged = false;
        if (existingOutbound is null)
        {
            outbounds.Add(ourOutbound.DeepClone());
            outboundChanged = true;
            changes.Add($"افزودن Outbound «{tag}» (freedom → 127.0.0.1:{internalHttpsPort}، محدود به همان مقصد با finalRules).");
        }
        else if (JsonNode.DeepEquals(existingOutbound, ourOutbound))
        {
            changes.Add($"Outbound «{tag}» از قبل دقیقاً با تنظیمات محصول موجود است (بدون تغییر).");
        }
        else
        {
            return SanaeiMergePlan.ConflictAbort(
                $"Outbound دیگری با تگ «{tag}» وجود دارد اما تنظیمات آن با محصول مطابقت ندارد؛ بدون تأیید شما بازنویسی نمی‌شود.",
                templateJson);
        }

        // ---------------- routing rule ----------------
        if (root["routing"] is not JsonObject routing)
        {
            routing = new JsonObject();
            root["routing"] = routing;
        }

        if (routing["rules"] is not JsonArray rules)
        {
            rules = new JsonArray();
            routing["rules"] = rules;
        }

        var ruleIndex = 0;
        foreach (var node in rules)
        {
            if (node is JsonObject rule
                && string.Equals(rule["outboundTag"]?.GetValue<string>(), tag, StringComparison.Ordinal))
            {
                if (JsonNode.DeepEquals(rule, ourRule))
                {
                    changes.Add("قانون مسیریابی محصول از قبل دقیقاً با همین تنظیمات وجود دارد (بدون تغییر).");
                    return Finish(root, templateJson, changes, needsChanges: outboundChanged, ruleIndex: ruleIndex);
                }

                return SanaeiMergePlan.ConflictAbort(
                    "قانون مسیریابی دیگری با خروجی «" + tag + """» وجود دارد که با محصول مطابقت ندارد؛ بدون تأیید شما بازنویسی نمی‌شود.""",
                    templateJson);
            }

            ruleIndex++;
        }

        // No rule feeds our outbound yet — check that the SAME domain+inbound
        // pair is not already routed somewhere else (ambiguous setup).
        var wantedDomain = $"full:{domain}";
        foreach (var node in rules)
        {
            if (node is not JsonObject rule || rule["domain"] is not JsonArray domains)
            {
                continue;
            }

            var hasWanted = domains.Any(d => string.Equals(d?.GetValue<string>(), wantedDomain, StringComparison.Ordinal));
            if (!hasWanted)
            {
                continue;
            }

            if (rule["inboundTag"] is JsonArray tags
                && tags.Any(t => string.Equals(t?.GetValue<string>(), selectedInboundTag, StringComparison.Ordinal)))
            {
                return SanaeiMergePlan.ConflictAbort(
                    "دامنه «" + domain + """» روی همین Inbound از قبل به Outbound دیگری مسیریابی شده؛ تداخل باید پیش از تغییر بررسی شود.""",
                    templateJson);
            }
        }

        var insertAt = ComputeInsertionIndex(rules);
        rules.Insert(insertAt, ourRule.DeepClone());
        changes.Add($"افزودن قانون مسیریابی (inboundTag «{selectedInboundTag}» + دامنه «full:{domain}» → «{tag}») در موقعیت {insertAt + 1} — بعد از قوانین API/جلوگیری از Private و قبل از قوانین عمومی GeoIP/GeoSite.");

        return Finish(root, templateJson, changes, needsChanges: true, ruleIndex: insertAt);
    }

    /// <summary>
    /// Insertion index: right after the last API / private-protection rule and
    /// before the first generic GeoIP/GeoSite / final rule. When no such rules
    /// exist the rule is placed first (a specific domain+inbound match can
    /// safely precede generic rules).
    /// </summary>
    internal static int ComputeInsertionIndex(JsonArray rules)
    {
        var lastProtection = -1;
        for (var i = 0; i < rules.Count; i++)
        {
            if (rules[i] is JsonObject { } rule && IsApiOrPrivateProtection(rule))
            {
                lastProtection = i;
            }
        }

        return lastProtection + 1;
    }

    /// <summary>API rules and rules protecting the private/loopback network.</summary>
    internal static bool IsApiOrPrivateProtection(JsonObject rule)
    {
        if (string.Equals(rule["outboundTag"]?.GetValue<string>(), "api", StringComparison.Ordinal))
        {
            return true;
        }

        if (rule["inboundTag"] is JsonArray inboundTags
            && inboundTags.Any(t => string.Equals(t?.GetValue<string>(), "api", StringComparison.Ordinal)))
        {
            return true;
        }

        if (rule["ip"] is JsonArray ips)
        {
            foreach (var ip in ips)
            {
                var value = ip?.GetValue<string>();
                if (string.Equals(value, "geoip:private", StringComparison.Ordinal)
                    || value is not null && (value.StartsWith("10.", StringComparison.Ordinal)
                                             || value.StartsWith("192.168.", StringComparison.Ordinal)
                                             || value.StartsWith("172.16.", StringComparison.Ordinal)
                                             || value.StartsWith("172.17.", StringComparison.Ordinal)
                                             || value.StartsWith("172.18.", StringComparison.Ordinal)
                                             || value.StartsWith("172.19.", StringComparison.Ordinal)
                                             || value.StartsWith("172.20.", StringComparison.Ordinal)
                                             || value.StartsWith("172.21.", StringComparison.Ordinal)
                                             || value.StartsWith("172.22.", StringComparison.Ordinal)
                                             || value.StartsWith("172.23.", StringComparison.Ordinal)
                                             || value.StartsWith("172.24.", StringComparison.Ordinal)
                                             || value.StartsWith("172.25.", StringComparison.Ordinal)
                                             || value.StartsWith("172.26.", StringComparison.Ordinal)
                                             || value.StartsWith("172.27.", StringComparison.Ordinal)
                                             || value.StartsWith("172.28.", StringComparison.Ordinal)
                                             || value.StartsWith("172.29.", StringComparison.Ordinal)
                                             || value.StartsWith("172.30.", StringComparison.Ordinal)
                                             || value.StartsWith("172.31.", StringComparison.Ordinal)
                                             || value.StartsWith("127.0.0.0", StringComparison.Ordinal)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static SanaeiMergePlan Finish(
        JsonObject merged,
        string originalTemplateJson,
        List<string> changes,
        bool needsChanges,
        int ruleIndex)
    {
        var newJson = merged.ToJsonString(Pretty);
        var actuallyChanged = needsChanges && !string.Equals(newJson, originalTemplateJson, StringComparison.Ordinal);
        return new SanaeiMergePlan
        {
            NeedsChanges = actuallyChanged,
            NewTemplateJson = actuallyChanged ? newJson : null,
            EffectiveTemplateJson = actuallyChanged ? newJson : originalTemplateJson,
            Changes = changes,
            RuleIndex = ruleIndex,
        };
    }
}
