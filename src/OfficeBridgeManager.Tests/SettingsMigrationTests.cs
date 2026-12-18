using System.Text.Json.Nodes;
using OfficeBridgeManager.Core.Constants;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Infrastructure.Storage;
using Xunit;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// v0.1.0 → v0.2.0 settings migration: crmHost/crmPort become
/// targetHost/targetPort, nothing else is lost, a verbatim backup of the
/// original file is kept and reruns are idempotent.
/// </summary>
public sealed class SettingsMigrationTests : IDisposable
{
    private readonly TestPathProvider _paths;

    public SettingsMigrationTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-mig-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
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

    private const string LegacyFile = """
        {
          "vps": {
            "host": "198.51.100.20",
            "sshPort": 2222,
            "sshUsername": "root",
            "authMode": "Password",
            "xrayBinaryPath": "/usr/local/x-ui/bin/xray-linux-amd64",
            "tlsCertificatePath": "/root/cert/example/fullchain.pem",
            "tlsPrivateKeyPath": "/root/cert/example/privkey.pem",
            "portalPort": 2443,
            "localTunnelPort": 18080
          },
          "bridge": {
            "v2RayNXrayPath": "C:\\\\Program Files\\\\v2rayN Desktop\\\\bin\\\\xray\\\\xray.exe",
            "crmHost": "192.168.10.20",
            "crmPort": 8080
          },
          "profileUuid": "01234567-89ab-cdef-0123-456789abcdef",
          "theme": "Dark",
          "initialSetupCompleted": true
        }
        """;

    [Fact]
    public void Migrator_RenamesOnlyTheLegacyBridgeKeys()
    {
        var (migrated, changed) = SettingsMigrator.Migrate(LegacyFile);

        Assert.True(changed);
        var node = JsonNode.Parse(migrated)!.AsObject();
        Assert.Equal("192.168.10.20", node["bridge"]!["targetHost"]!.GetValue<string>());
        Assert.Equal(8080, node["bridge"]!["targetPort"]!.GetValue<int>());
        Assert.Null(node["bridge"]!["crmHost"]);
        // Everything else preserved.
        Assert.Equal("198.51.100.20", node["vps"]!["host"]!.GetValue<string>());
        Assert.Equal(2443, node["vps"]!["portalPort"]!.GetValue<int>());
        Assert.Equal("01234567-89ab-cdef-0123-456789abcdef", node["profileUuid"]!.GetValue<string>());
    }

    [Fact]
    public void Migrator_IsIdempotent()
    {
        var first = SettingsMigrator.Migrate(LegacyFile);
        var second = SettingsMigrator.Migrate(first.Json);

        Assert.False(second.Changed);
        Assert.Equal(first.Json, second.Json);
    }

    [Fact]
    public void Migrator_NewSchemaFilesPassUnchanged()
    {
        Assert.False(SettingsMigrator.NeedsMigration("""{ "bridge": { "targetHost": "10.0.0.1" } }"""));
        Assert.False(SettingsMigrator.NeedsMigration("{}"));
    }

    [Fact]
    public void Migrator_HandMergedFileWithBothKeys_KeepsTheCurrentValue()
    {
        var both = """
            { "bridge": { "crmHost": "10.0.0.1", "targetHost": "10.0.0.2" } }
            """;
        var (migrated, _) = SettingsMigrator.Migrate(both);

        var node = JsonNode.Parse(migrated)!.AsObject();
        Assert.Equal("10.0.0.2", node["bridge"]!["targetHost"]!.GetValue<string>());
        Assert.Null(node["bridge"]!["crmHost"]);
    }

    [Fact]
    public async Task SettingsService_LoadsLegacyFile_MigratesAndBacksUpTheOriginal()
    {
        File.WriteAllText(_paths.SettingsFilePath, LegacyFile);
        var service = new SettingsService(_paths);

        // Values migrated in memory.
        Assert.Equal("192.168.10.20", service.Current.Bridge.TargetHost);
        Assert.Equal(8080, service.Current.Bridge.TargetPort);
        Assert.Equal("198.51.100.20", service.Current.Vps.Host);
        Assert.Equal(2443, service.Current.Vps.PortalPort);
        Assert.Equal(new Guid("01234567-89ab-cdef-0123-456789abcdef"), service.Current.ProfileUuid);
        Assert.True(service.Current.InitialSetupCompleted);

        // A verbatim backup of the pre-migration file was kept on disk.
        Assert.True(File.Exists(_paths.SettingsFilePath + ".legacy-v0.1.bak"));
        Assert.Equal(LegacyFile, File.ReadAllText(_paths.SettingsFilePath + ".legacy-v0.1.bak"));

        // Saving writes the new schema only — and stays loadable.
        await service.SaveAsync(service.Current, CancellationToken.None);
        var reloaded = new SettingsService(_paths).Current;
        Assert.Equal("192.168.10.20", reloaded.Bridge.TargetHost);
        Assert.Equal(8080, reloaded.Bridge.TargetPort);
        Assert.DoesNotContain("crmHost", File.ReadAllText(_paths.SettingsFilePath));
    }

    [Fact]
    public void SettingsService_LoadingTwice_KeepsSingleBackup()
    {
        File.WriteAllText(_paths.SettingsFilePath, LegacyFile);
        _ = new SettingsService(_paths);
        _ = new SettingsService(_paths);

        Assert.Single(Directory.GetFiles(_paths.ProgramDataDir, "settings.json.legacy-v0.1.bak"));
    }
}

public sealed class V2RayNRuleExportTests
{
    [Fact]
    public void RuleJson_HasTheExactDocumentedShape()
    {
        var json = V2RayNRuleExport.BuildRoutingRuleJson("office.example.com");

        var node = JsonNode.Parse(json)!.AsObject();
        Assert.Equal("field", node["type"]!.GetValue<string>());
        Assert.Equal("full:office.example.com", node["domain"]![0]!.GetValue<string>());
        Assert.Equal(WellKnown.V2RayNExportOutboundTag, node["outboundTag"]!.GetValue<string>());
        Assert.Single(node["domain"]!.AsArray());
    }

    [Fact]
    public void EmptyDomain_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => V2RayNRuleExport.BuildRoutingRuleJson(" "));
    }

    [Fact]
    public void Guide_MentionsRoutingAndExplicitChoice()
    {
        Assert.Contains("تنظیمات مسیریابی", V2RayNRuleExport.V2RayNImportGuide);
        Assert.Contains("هیچ پروفایلی را تغییر نمی‌دهد", V2RayNRuleExport.V2RayNImportGuide);
    }
}

public sealed class GenericDefaultsTests
{
    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OfficeBridgeManager.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName;
    }

    [Fact]
    public void WellKnown_CarriesNoPrivateInfrastructureValues()
    {
        // The constants file must stay free of any personal value: real IPs,
        // domains, cert paths, UUIDs or the v0.1.0 CRM redirect location.
        var repo = FindRepoRoot();
        Assert.NotNull(repo);
        var source = File.ReadAllText(Path.Combine(repo,
            "src", "OfficeBridgeManager.Core", "Constants", "WellKnown.cs"));

        Assert.DoesNotContain("85.9.106.5", source);
        Assert.DoesNotContain("192.168.1.", source);
        Assert.DoesNotContain("Cartables", source);
        Assert.DoesNotContain("/root/cert", source);
    }

    [Fact]
    public void AppSettingsDefaults_AreGenericOnly()
    {
        var fresh = new AppSettings();
        fresh.Normalize();

        Assert.Equal(string.Empty, fresh.Vps.Host);
        Assert.Equal(string.Empty, fresh.Vps.TlsCertificatePath);
        Assert.Equal(string.Empty, fresh.Vps.TlsPrivateKeyPath);
        Assert.Equal(string.Empty, fresh.Bridge.TargetHost);
        Assert.Equal(0, fresh.Bridge.TargetPort);
        Assert.Equal(string.Empty, fresh.Integration.Domain);
        Assert.Equal(WellKnown.DefaultVpsXrayBinary, fresh.Vps.XrayBinaryPath);
        Assert.Equal(WellKnown.CaddyDefaultCaddyfilePath, fresh.Vps.CaddyfilePath);
    }
}
