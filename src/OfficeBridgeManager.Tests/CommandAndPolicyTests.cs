using Xunit;
using OfficeBridgeManager.Core.Logic;
using OfficeBridgeManager.Core.Models;

namespace OfficeBridgeManager.Tests;

public sealed class SafeCommandTests
{
    [Theory]
    [InlineData("simple")]
    [InlineData("with space")]
    [InlineData("with'quote")]
    [InlineData("$(rm -rf /)")]
    [InlineData("; rm -rf /")]
    [InlineData("`id`")]
    [InlineData("a\nnewline")]
    [InlineData("'}{; awk system('rm')")]
    public void Quote_WrapsValueSoShellCannotInterpretIt(string input)
    {
        var quoted = SafeCommand.Quote(input);

        // Exact transformation: the value sits inside single quotes with
        // internal quotes escaped the only way POSIX allows.
        var expected = "'" + input.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        Assert.Equal(expected, quoted);
        Assert.StartsWith("'", quoted);
        Assert.EndsWith("'", quoted);
    }

    [Fact]
    public void Quote_Empty_IsTwoQuotes()
    {
        Assert.Equal("''", SafeCommand.Quote(null));
        Assert.Equal("''", SafeCommand.Quote(string.Empty));
    }

    [Fact]
    public void Chmod_RejectsNonOctalModes()
    {
        Assert.Throws<ArgumentException>(() => SafeCommand.Chmod("644; rm -rf /", "/etc/passwd"));
    }

    [Fact]
    public void ValidateConfig_ContainsTestFlagAndQuotedPaths()
    {
        var command = SafeCommand.ValidateConfig("/usr/local/x-ui/bin/xray-linux-amd64", "/etc/xray-office/portal.json");

        Assert.Contains("run -test -c", command);
        Assert.Contains("'/usr/local/x-ui/bin/xray-linux-amd64'", command);
        Assert.Contains("'/etc/xray-office/portal.json'", command);
    }
}

public sealed class PathPolicyTests
{
    private readonly VpsSettings _settings = new()
    {
        Host = "203.0.113.10",
        TlsCertificatePath = "/etc/ssl/officebridge/fullchain.pem",
        TlsPrivateKeyPath = "/etc/ssl/officebridge/privkey.pem",
    };

    [Fact]
    public void WritingXuiConfig_IsAlwaysDenied()
    {
        var result = PathPolicy.CheckAccess(
            "/usr/local/x-ui/bin/config.json", FileAccessIntent.Write, _settings);
        Assert.False(result.Allowed);
    }

    [Theory]
    [InlineData("/usr/local/x-ui/bin/config.json")]
    [InlineData("/etc/systemd/system/x-ui.service")]
    [InlineData("/etc/ipsec.conf")]
    [InlineData("/etc/strongswan.conf")]
    [InlineData("/etc/dfr/config")]
    [InlineData("/etc/wireguard/wg0.conf")]
    public void ProtectedForeignResources_AreDeniedForWrite(string path)
    {
        var result = PathPolicy.CheckAccess(path, FileAccessIntent.Write, _settings);
        Assert.False(result.Allowed);
    }

    [Theory]
    [InlineData("/etc/xray-office/portal.json")]
    [InlineData("/etc/xray-office/portal.json.new")]
    [InlineData("/etc/xray-office/portal.json.validate-tmp")]
    [InlineData("/etc/systemd/system/xray-office-portal.service")]
    [InlineData("/etc/systemd/system/xray-office-portal.service.new")]
    [InlineData("/var/log/xray-office")]
    [InlineData("/var/log/xray-office/access.log")]
    public void OurOwnPaths_AreAllowedForWrite(string path)
    {
        var result = PathPolicy.CheckAccess(path, FileAccessIntent.Write, _settings);
        Assert.True(result.Allowed);
    }

    [Theory]
    [InlineData("/etc")]
    [InlineData("/etc/hostname")]
    [InlineData("/root")]
    [InlineData("/home")]
    public void ArbitrarySystemPaths_AreDeniedForWrite(string path)
    {
        var result = PathPolicy.CheckAccess(path, FileAccessIntent.Write, _settings);
        Assert.False(result.Allowed);
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData("/etc/xray-office/../x-ui/config.json")]
    [InlineData("/etc\nmalicious")]
    public void MalformedPaths_AreDenied(string path)
    {
        var result = PathPolicy.CheckAccess(path, FileAccessIntent.Write, _settings);
        Assert.False(result.Allowed);
    }

    [Fact]
    public void ReadingCertificateAndBinaryPaths_IsAllowed()
    {
        Assert.True(PathPolicy.CheckAccess(_settings.XrayBinaryPath, FileAccessIntent.Read, _settings).Allowed);
        Assert.True(PathPolicy.CheckAccess(_settings.TlsCertificatePath, FileAccessIntent.Read, _settings).Allowed);
        Assert.True(PathPolicy.CheckAccess(_settings.TlsPrivateKeyPath, FileAccessIntent.Read, _settings).Allowed);
    }
}

public sealed class ValidatorsTests
{
    private readonly AppSettings _settings = new()
    {
        Vps =
        {
            Host = "203.0.113.10",
            TlsCertificatePath = "/etc/ssl/officebridge/fullchain.pem",
            TlsPrivateKeyPath = "/etc/ssl/officebridge/privkey.pem",
        },
        Bridge =
        {
            TargetHost = "192.168.10.20",
            TargetPort = 8080,
        },
    };

    [Fact]
    public void DefaultSettings_CarryNoPrivateValues_AreInvalidUntilWizardInput()
    {
        // Privacy mandate: a fresh install has NO host / internal service /
        // TLS paths, so validation forces the wizard to collect them.
        var fresh = new AppSettings();
        fresh.Normalize();
        Assert.Equal(string.Empty, fresh.Vps.Host);
        Assert.Equal(string.Empty, fresh.Bridge.TargetHost);
        Assert.Equal(0, fresh.Bridge.TargetPort);
        Assert.NotEmpty(Validators.ValidateSettings(fresh));
    }

    [Fact]
    public void ValidFixtureSettings_PassValidation()
    {
        Assert.Empty(Validators.ValidateSettings(_settings));
    }

    [Theory]
    [InlineData("office.example.com", true)]   // documentation sample
    [InlineData("internal.example.com", true)]
    [InlineData("not a domain", false)]
    [InlineData("192.168.10.20", false)]        // an IP is not a domain
    [InlineData("https://office.example.com", false)]
    public void DomainValidation_Works(string domain, bool expected)
    {
        Assert.Equal(expected, Validators.IsValidDomain(domain));
    }

    [Fact]
    public void SanaeiMode_RequiresDomainAndSelectedInbound()
    {
        _settings.Integration.Mode = IntegrationMode.SanaeiIntegration;
        var missing = Validators.ValidateSettings(_settings);
        Assert.Contains(missing, m => m.Contains("دامنه"));
        Assert.Contains(missing, m => m.Contains("Inbound"));

        _settings.Integration.Domain = "office.example.com";
        _settings.Integration.SelectedInboundTag = "in-443-tcp";
        Assert.Empty(Validators.ValidateSettings(_settings));
    }

    [Fact]
    public void SanaeiMode_DoesNotRequirePortalTlsPaths()
    {
        _settings.Vps.TlsCertificatePath = string.Empty;
        _settings.Vps.TlsPrivateKeyPath = string.Empty;
        _settings.Integration.Mode = IntegrationMode.SanaeiIntegration;
        _settings.Integration.Domain = "office.example.com";
        _settings.Integration.SelectedInboundTag = "in-443-tcp";
        Assert.Empty(Validators.ValidateSettings(_settings));
    }

    [Fact]
    public void InvalidHost_IsReported()
    {
        _settings.Vps.Host = "not a host!";
        Assert.Contains(Validators.ValidateSettings(_settings), m => m.Contains("VPS"));
    }

    [Fact]
    public void EqualPortalAndTunnelPorts_AreRejected()
    {
        _settings.Vps.PortalPort = 2053;
        _settings.Vps.LocalTunnelPort = 2053;
        Assert.NotEmpty(Validators.ValidateSettings(_settings));
    }

    [Fact]
    public void NonIpCrmHost_IsRejected()
    {
        _settings.Bridge.TargetHost = "internal.example.com";
        Assert.NotEmpty(Validators.ValidateSettings(_settings));
    }

    [Fact]
    public void PrivateKeyModeWithoutKeyFile_IsRejected()
    {
        _settings.Vps.AuthMode = SshAuthMode.PrivateKey;
        _settings.Vps.PrivateKeyPath = null;
        Assert.NotEmpty(Validators.ValidateSettings(_settings));

        _settings.Vps.PrivateKeyPath = @"C:\Users\me\id_ed25519";
        Assert.Empty(Validators.ValidateSettings(_settings));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void InvalidPorts_AreRejected(int port)
    {
        Assert.False(Validators.IsValidPort(port));
    }

    [Fact]
    public void WindowsXrayPath_MustBeAbsoluteWindowsPath()
    {
        Assert.False(Validators.IsValidWindowsAbsolutePath(@"xray.exe"));
        Assert.True(Validators.IsValidWindowsAbsolutePath(@"C:\Program Files\v2rayN Desktop\bin\xray\xray.exe"));
    }
}
