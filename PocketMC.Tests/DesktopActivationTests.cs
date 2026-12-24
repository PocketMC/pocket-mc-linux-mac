using PocketMC.App.Services;
namespace PocketMC.Tests;
public sealed class DesktopActivationTests
{
    [Theory]
    [InlineData("pocketmc://open","dashboard")]
    [InlineData("pocketmc://settings","settings")]
    [InlineData("https://example.org",null)]
    [InlineData("pocketmc://attacker@settings",null)]
    [InlineData("pocketmc://settings/execute",null)]
    [InlineData("pocketmc://start-server",null)]
    public void AcceptsNavigationOnly(string input,string? expected)=>Assert.Equal(expected,DesktopActivation.SelectRoute([input]));

    [Fact] public void AccountLinkNeverPersistsOrForwardsQueryCredentials()
    {
        Assert.Equal(new[]{"pocketmc://remote"},DesktopActivation.ForwardableArguments(["pocketmc://associate-discord?apiKey=discard&apiUrl=https://example.invalid"]));
    }
}
