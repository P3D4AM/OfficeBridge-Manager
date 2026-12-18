using System.Text.Json.Nodes;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using Xunit;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// The pure Sanaei merge — the safety-critical core of the integration:
/// only the office-crm outbound and one routing rule are ever added, the
/// placement is deterministic, reruns are idempotent and conflicts abort.
/// </summary>
public sealed class SanaeiMergeTests
{
    private const string Domain = "office.example.com";
    private const string Inbound = "in-443-tcp";

    [Fact]
    public void FirstMerge_AddsOutboundAndRule_AtTheCorrectPosition()
    {
        var plan = SanaeiMerge.Merge(SanaeiFixture.DefaultTemplate, Inbound, Domain, 8443);

        Assert.Null(plan.Conflict);
        Assert.True(plan.NeedsChanges);

        var merged = JsonNode.Parse(plan.NewTemplateJson!)!.AsObject();

        // Outbound appended.
        var outbound = merged["outbounds"]!.AsArray()
            .Single(o => o!["tag"]!.GetValue<string>() == WellKnown.SanaeiOutboundTag);
        Assert.Equal("freedom", outbound!["protocol"]!.GetValue<string>());
        Assert.Equal("127.0.0.1:8443", outbound["settings"]!["redirect"]!.GetValue<string>());
        var finalRules = outbound["settings"]!["finalRules"]!.AsArray();
        Assert.Equal("allow", finalRules[0]!["action"]!.GetValue<string>());
        Assert.Equal("127.0.0.1", finalRules[0]!["ip"]![0]!.GetValue<string>());
        Assert.Equal("8443", finalRules[0]!["port"]!.GetValue<string>());
        Assert.Equal("block", finalRules[1]!["action"]!.GetValue<string>());

        // Rule inserted AFTER the api + private-protection rules and BEFORE
        // the GeoIP rule: fixture rules = [api(0), private(1), geo(2), bt(3), final(4)].
        var rules = merged["routing"]!["rules"]!.AsArray();
        Assert.Equal(6, rules.Count);
        Assert.Equal(2, plan.RuleIndex);
        Assert.Equal("api", rules[0]!["outboundTag"]!.GetValue<string>());
        var ours = rules[2]!.AsObject();
        Assert.Equal(WellKnown.SanaeiOutboundTag, ours["outboundTag"]!.GetValue<string>());
        Assert.Equal(Inbound, ours["inboundTag"]![0]!.GetValue<string>());
        Assert.Equal("full:" + Domain, ours["domain"]![0]!.GetValue<string>());
    }

    [Fact]
    public void Rerun_IsIdempotent_NoDuplicatesNoChanges()
    {
        var first = SanaeiMerge.Merge(SanaeiFixture.DefaultTemplate, Inbound, Domain, 8443);
        var second = SanaeiMerge.Merge(first.EffectiveTemplateJson, Inbound, Domain, 8443);

        Assert.Null(second.Conflict);
        Assert.False(second.NeedsChanges);
        Assert.Null(second.NewTemplateJson);

        var rules = JsonNode.Parse(second.EffectiveTemplateJson)!.AsObject()["routing"]!["rules"]!.AsArray();
        Assert.Equal(
            rules.Count(r => r!["outboundTag"]?.GetValue<string>() == WellKnown.SanaeiOutboundTag),
            1);

        var outbounds = JsonNode.Parse(second.EffectiveTemplateJson)!.AsObject()["outbounds"]!.AsArray();
        Assert.Equal(
            outbounds.Count(o => o!["tag"]?.GetValue<string>() == WellKnown.SanaeiOutboundTag),
            1);
    }

    [Fact]
    public void EverythingElseIsPreserved_OutboundsRulesUsersAndStructure()
    {
        var plan = SanaeiMerge.Merge(SanaeiFixture.DefaultTemplate, Inbound, Domain, 8443);
        var before = JsonNode.Parse(SanaeiFixture.DefaultTemplate)!.AsObject();
        var after = JsonNode.Parse(plan.NewTemplateJson!)!.AsObject();

        // Original outbounds untouched (identity by tag).
        foreach (var tag in new[] { "direct", "blocked", "dns-out" })
        {
            var old = before["outbounds"]!.AsArray().Single(o => o!["tag"]!.GetValue<string>() == tag);
            var kept = after["outbounds"]!.AsArray().Single(o => o!["tag"]!.GetValue<string>() == tag);
            Assert.True(JsonNode.DeepEquals(old, kept), $"outbound {tag} changed");
        }

        // Original routing rules untouched.
        foreach (var rule in before["routing"]!["rules"]!.AsArray())
        {
            Assert.Contains(after["routing"]!["rules"]!.AsArray(),
                r => JsonNode.DeepEquals(r, rule));
        }

        // Unrelated root sections preserved verbatim.
        Assert.True(JsonNode.DeepEquals(before["log"], after["log"]));
        Assert.True(JsonNode.DeepEquals(before["api"], after["api"]));
        Assert.True(JsonNode.DeepEquals(before["policy"], after["policy"]));
    }

    [Fact]
    public void ExistingForeignOutboundWithOurTag_IsAConflict_NeverOverwritten()
    {
        var template = JsonNode.Parse(SanaeiFixture.DefaultTemplate)!.AsObject();
        template["outbounds"]!.AsArray().Add(new JsonObject
        {
            ["tag"] = WellKnown.SanaeiOutboundTag,
            ["protocol"] = "freedom",
            ["settings"] = new JsonObject { ["redirect"] = "10.9.9.9:1" },
        });

        var plan = SanaeiMerge.Merge(template.ToJsonString(), Inbound, Domain, 8443);

        Assert.NotNull(plan.Conflict);
        Assert.Null(plan.NewTemplateJson);
        Assert.Contains("بازنویسی نمی‌شود", plan.Conflict);
    }

    [Fact]
    public void ExistingDifferentRuleWithOurOutbound_IsAConflict()
    {
        var template = JsonNode.Parse(SanaeiFixture.DefaultTemplate)!.AsObject();
        template["routing"]!["rules"]!.AsArray().Add(new JsonObject
        {
            ["type"] = "field",
            ["inboundTag"] = new JsonArray { "someone-else" },
            ["domain"] = new JsonArray { "full:other.example.com" },
            ["outboundTag"] = WellKnown.SanaeiOutboundTag,
        });

        var plan = SanaeiMerge.Merge(template.ToJsonString(), Inbound, Domain, 8443);
        Assert.NotNull(plan.Conflict);
    }

    [Fact]
    public void SameDomainAlreadyRoutedOnSameInbound_IsAConflict()
    {
        var template = JsonNode.Parse(SanaeiFixture.DefaultTemplate)!.AsObject();
        template["routing"]!["rules"]!.AsArray().Insert(0, new JsonObject
        {
            ["type"] = "field",
            ["inboundTag"] = new JsonArray { Inbound },
            ["domain"] = new JsonArray { "full:" + Domain },
            ["outboundTag"] = "direct",
        });

        var plan = SanaeiMerge.Merge(template.ToJsonString(), Inbound, Domain, 8443);
        Assert.NotNull(plan.Conflict);
        Assert.Contains("تداخل", plan.Conflict);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2,3]")]
    public void BrokenTemplate_IsAConflict(string template)
    {
        var plan = SanaeiMerge.Merge(template, Inbound, Domain, 8443);
        Assert.NotNull(plan.Conflict);
    }

    [Fact]
    public void MissingSelectionOrDomain_IsAConflict()
    {
        Assert.NotNull(SanaeiMerge.Merge(SanaeiFixture.DefaultTemplate, "", Domain, 8443).Conflict);
        Assert.NotNull(SanaeiMerge.Merge(SanaeiFixture.DefaultTemplate, Inbound, "", 8443).Conflict);
    }

    [Fact]
    public void InsertionIndex_RulesWithoutProtectionZone_GoesFirst()
    {
        var template = JsonNode.Parse(SanaeiFixture.DefaultTemplate)!.AsObject();
        template["routing"]!["rules"] = new JsonArray(new JsonObject
        {
            ["type"] = "field",
            ["ip"] = new JsonArray { "geoip:cn" },
            ["outboundTag"] = "blocked",
        });

        var plan = SanaeiMerge.Merge(template.ToJsonString(), Inbound, Domain, 8443);
        var rules = JsonNode.Parse(plan.EffectiveTemplateJson)!.AsObject()["routing"]!["rules"]!.AsArray();
        Assert.Equal(0, plan.RuleIndex);
        Assert.Equal(WellKnown.SanaeiOutboundTag, rules[0]!["outboundTag"]!.GetValue<string>());
    }

    [Fact]
    public void ApiOrPrivateProtectionClassification()
    {
        Assert.True(SanaeiMerge.IsApiOrPrivateProtection(new JsonObject
        {
            ["inboundTag"] = new JsonArray { "api" },
            ["outboundTag"] = "api",
        }));
        Assert.True(SanaeiMerge.IsApiOrPrivateProtection(new JsonObject
        {
            ["ip"] = new JsonArray { "geoip:private" },
            ["outboundTag"] = "blocked",
        }));
        Assert.True(SanaeiMerge.IsApiOrPrivateProtection(new JsonObject
        {
            ["ip"] = new JsonArray { "192.168.10.0/24", "10.0.0.0/8" },
            ["outboundTag"] = "blocked",
        }));
        Assert.False(SanaeiMerge.IsApiOrPrivateProtection(new JsonObject
        {
            ["ip"] = new JsonArray { "geoip:cn" },
            ["outboundTag"] = "blocked",
        }));
        Assert.False(SanaeiMerge.IsApiOrPrivateProtection(new JsonObject
        {
            ["protocol"] = new JsonArray { "bittorrent" },
            ["outboundTag"] = "blocked",
        }));
    }
}
