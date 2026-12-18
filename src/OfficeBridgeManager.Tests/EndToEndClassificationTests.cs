using OfficeBridgeManager.Core.Models;
using OfficeBridgeManager.Infrastructure.Remote;
using OfficeBridgeManager.Infrastructure.Storage;
using Xunit;

namespace OfficeBridgeManager.Tests;

/// <summary>
/// Authorized/unauthorized access classification of the end-to-end test:
/// any HTTP answer (2xx/3xx, 302 being the documented optimum) proves the
/// whole authorized chain works; no answer localizes the failing component.
/// The destination restriction (unauthorized targets blocked) is covered by
/// the finalRules tests in XrayConfigServiceTests.
/// </summary>
public sealed class EndToEndClassificationTests : IDisposable
{
    private readonly TestPathProvider _paths;
    private readonly FakeSshService _ssh = new() { Connected = true };
    private readonly SettingsService _settings;
    private readonly EndToEndTester _tester;

    public EndToEndClassificationTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "obm-e2e-" + Guid.NewGuid().ToString("N"));
        _paths = new TestPathProvider(root);
        _settings = new SettingsService(_paths);

        var s = _settings.Current;
        s.Vps.Host = "203.0.113.10";          // TEST-NET (documentation) address
        s.Bridge.TargetHost = "192.168.10.20";
        s.Bridge.TargetPort = 8080;

        _tester = new EndToEndTester(_ssh, _settings);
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

    [Theory]
    [InlineData("302|http://internal.example/", true)]
    [InlineData("200|", true)]
    [InlineData("204|", true)]
    [InlineData("500|", true)]
    [InlineData("404|", true)]
    public async Task AnyHttpAnswer_MeansTheAuthorizedChainWorks(string curlOutput, bool expected)
    {
        _ssh.CurlOutput = curlOutput;

        var result = await _tester.TestViaPortalAsync(CancellationToken.None);

        Assert.Equal(expected, result.Success);
        Assert.NotNull(result.HttpCode);
    }

    [Fact]
    public async Task Redirect302_IsTheDocumentedOptimum()
    {
        _ssh.CurlOutput = "302|https://internal.example/home";

        var result = await _tester.TestViaPortalAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(302, result.HttpCode);
        Assert.Equal("https://internal.example/home", result.RedirectLocation);
        Assert.Contains("مورد انتظار", result.Detail); // "expected behaviour of the internal service"
    }

    [Fact]
    public async Task NoHttpAnswer_IsAFailure_WithClassifiedComponent()
    {
        // The portal loopback answers nothing: the test retries, then
        // classifies where the authorized chain breaks. With a TEST-NET VPS
        // address the TCP probe fails first → the TCP component is reported.
        _ssh.CurlOutput = string.Empty;

        var result = await _tester.TestViaPortalAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Null(result.HttpCode);
        Assert.Equal(TunnelFailureComponent.Tcp, result.FailureComponent);
        Assert.Contains("بررسی", result.Detail);
    }
}
