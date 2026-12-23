using System.Net;
using PocketMC.Infrastructure.Services;
using PocketMC.Tests.Services;
namespace PocketMC.Tests;

public sealed class DesktopReleaseChannelTests
{
    [Theory]
    [InlineData("v1.10.0", "1.9.0", true)]
    [InlineData("v1.2.0.0", "1.2", false)]
    [InlineData("v1.1.0", "1.2.0", false)]
    [InlineData("garbage", "1.2.0", false)]
    public async Task NeverDowngradesOrTreatsInvalidTagsAsUpdates(string tag,string installed,bool expected)
    {
        using var http=new HttpClient(new MockHttpMessageHandler($$"""{"tag_name":"{{tag}}"}"""));
        Assert.Equal(expected,(await new UpdateService(installed,http).CheckForUpdatesAsync()).IsUpdateAvailable);
    }
    [Fact]
    public async Task PreviewIgnoresDraftAndChoosesHighestRealVersion()
    {
        using var http=new HttpClient(new MockHttpMessageHandler("""[{"tag_name":"v2.1","draft":true},{"tag_name":"v2.0-rc.2","prerelease":true},{"tag_name":"v2.0-rc.11","prerelease":true}]"""));
        var result=await new UpdateService("2.0-rc.3",http).CheckForUpdatesAsync(true);
        Assert.Equal("v2.0-rc.11",result.LatestVersionTag);
        Assert.EndsWith("/releases/tag/v2.0-rc.11",result.ReleaseUrl);
    }
    [Fact]
    public async Task OfflineIsNotPresentedAsUpToDate()
    {
        using var http=new HttpClient(new MockHttpMessageHandler("",HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<HttpRequestException>(()=>new UpdateService("1.0",http).CheckForUpdatesAsync());
    }
}
