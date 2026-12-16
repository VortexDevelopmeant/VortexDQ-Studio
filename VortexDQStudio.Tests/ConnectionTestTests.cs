using System.Net;
using VortexDQStudio.Studio;

namespace VortexDQStudio.Tests;

public sealed class ConnectionTestTests
{
    [Theory]
    [InlineData("104.21.52.5", true)]
    [InlineData("172.67.192.195", true)]
    [InlineData("2606:4700:3034::ac43:c0c3", true)]
    [InlineData("207.180.244.178", false)]
    [InlineData("192.168.1.10", false)]
    public void CloudflareProxyAddressesAreRecognised(string address, bool proxied) =>
        Assert.Equal(proxied, ConnectionTest.IsCloudflareProxy(IPAddress.Parse(address)));

    [Fact]
    public async Task AMissingCredentialIsReportedWithAFix()
    {
        var check = await ConnectionTest.CheckSrtPublishAsync(_ => throw new InvalidOperationException("Not signed in."));
        Assert.False(check.Passed);
        Assert.Contains("Sign in", check.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALoopbackNameResolves() =>
        Assert.True((await ConnectionTest.CheckNameAsync("localhost")).Passed);
}
