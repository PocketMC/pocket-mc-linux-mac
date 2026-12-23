using System.Net;
using System.Text.Json;
using PocketMC.App.Services;
using PocketMC.App.ViewModels;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;
using PocketMC.RemoteControl.Services;
using Xunit;

namespace PocketMC.Tests;

public sealed class DiscordAssociationTests : IDisposable
{
    private const string First = "https://pocketmc-welcome-bot-k1gq.onrender.com";
    private const string Second = "https://pocketmc-welcome-bot-1e5d.onrender.com";
    private const string User = "111111111111111111";
    private const string Other = "222222222222222222";
    private const string Synthetic = "fixture-only-token";
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly Store store = new();
    private readonly FakeBot bot = new();
    private readonly SettingsService settings;
    private readonly DiscordAssociationService service;
    private static string Link(string origin = First, string recipient = User) => $"pocketmc://associate-discord?userId={recipient}&apiUrl={Uri.EscapeDataString(origin)}&apiKey={Synthetic}";
    private static Task<bool> Yes(string user,string host) => Task.FromResult(true);
    public DiscordAssociationTests()
    {
        settings = new(root);
        service = new(settings,store,new HttpClient(bot));
    }
    public void Dispose() => Directory.Delete(root,true);

    [Fact]
    public async Task RoleRequiresConsentAndNewLinksDoNotOptIntoDashboardMessages()
    {
        var seen = "";
        Assert.Equal(DiscordLinkResult.Declined, await service.LinkAsync(Link(),(id,host) => {seen = id+"@"+host;return Task.FromResult(false);}));
        Assert.Equal(User+"@"+new Uri(First).Host, seen);
        Assert.Empty(bot.Calls); Assert.Empty(store.Values);
        Assert.Equal(DiscordLinkResult.Linked,await service.LinkAsync(Link(),Yes));
        var role = Assert.Single(bot.Calls);
        Assert.Equal(First+"/assign-role",role.Url); Assert.Equal(HttpMethod.Post,role.Method);
        Assert.Equal("Bearer "+Synthetic,role.Auth);
        var id = JsonDocument.Parse(role.Payload).RootElement.GetProperty("user_id");
        Assert.Equal(JsonValueKind.Number,id.ValueKind); Assert.Equal(ulong.Parse(User),id.GetUInt64());
        Assert.DoesNotContain(Synthetic,File.ReadAllText(Path.Combine(root,"settings.json")));
        Assert.Null(settings.Settings.DiscordApiKey); Assert.True(service.IsLinked);
        Assert.False(settings.Settings.EnableDiscordNotifications);
        Assert.False(await service.SendDashboardAsync("https://example.org/")); Assert.Single(bot.Calls);
    }

    [Fact]
    public async Task DeliveryBindsDeviceCredentialToAccountAndHostAndUnlinkStopsIt()
    {
        await service.LinkAsync(Link(Second),Yes);
        settings.Settings.EnableDiscordNotifications = true;
        settings.Settings.DiscordUserId = Other;
        Assert.False(await service.SendDashboardAsync("https://example.org/"));
        settings.Settings.DiscordUserId = User; settings.Settings.DiscordApiUrl = First;
        Assert.False(await service.SendDashboardAsync("https://example.org/"));
        settings.Settings.DiscordApiUrl = Second;
        Assert.True(await service.SendDashboardAsync("https://example.org/"));
        Assert.False(await service.SendDashboardAsync("https://example.org/"));
        var dm = bot.Calls.Last(); Assert.Equal(Second+"/send-dm",dm.Url);
        Assert.Equal(User,JsonDocument.Parse(dm.Payload).RootElement.GetProperty("user_id").GetString());
        await service.UnlinkAsync();
        Assert.Empty(store.Values); Assert.False(service.IsLinked); Assert.False(settings.Settings.EnableDiscordNotifications);
        Assert.False(await service.SendDashboardAsync("https://example.org/changed")); Assert.Equal(2,bot.Calls.Count);
    }

    [Fact]
    public async Task DeclinedReplacementAndFailedRoleLeaveWorkingLinkIntact()
    {
        await service.LinkAsync(Link(),Yes); settings.Settings.EnableDiscordNotifications = true;
        Assert.Equal(DiscordLinkResult.Declined, await service.LinkAsync(Link(Second,Other),(_,_)=>Task.FromResult(false)));
        bot.Status=HttpStatusCode.ServiceUnavailable;
        Assert.Equal(DiscordLinkResult.Unavailable,await service.LinkAsync(Link(Second,Other),Yes));
        Assert.Equal(User,settings.Settings.DiscordUserId); Assert.True(service.IsLinked);
        Assert.True(settings.Settings.EnableDiscordNotifications); Assert.Single(store.Values); Assert.Equal(2,bot.Calls.Count);
        bot.Status=HttpStatusCode.OK;
        Assert.Equal(DiscordLinkResult.Linked,await service.LinkAsync(Link(Second,Other),Yes));
        Assert.Single(store.Values); Assert.Equal(Other,settings.Settings.DiscordUserId); Assert.False(settings.Settings.EnableDiscordNotifications);
    }

    [Fact]
    public async Task UnapprovedBotOrMalformedLinkNeverUsesTransportOrForwardsCredentials()
    {
        var invalid = new[]{Link("https://example.com"),Link(First+"/custom"),Link(First+"?test=1"),Link(First,"42"),
            Link()+"&userId="+Other,Link().Replace("apiKey=","other="),Link().Replace("pocketmc://","https://")};
        foreach (var input in invalid)
            Assert.Equal(DiscordLinkResult.Invalid, await service.LinkAsync(input,(_,_)=>throw new Exception("no prompt expected")));
        Assert.Empty(bot.Calls); Assert.Empty(store.Values);
        Assert.Equal(new[]{"pocketmc://remote"},DesktopActivation.ForwardableArguments([Link()]));
    }

    [Fact]
    public async Task PastedLinkUsesTheSameDesktopConfirmationAndCanBeForgotten()
    {
        var args = new[] { "--unrelated", Link() };
        Assert.Equal(new[]{"--unrelated"}, DesktopActivation.HostArguments(args));
        var raw = DesktopActivation.ConsumeAssociation(args);
        Assert.Equal(new[]{"--unrelated","pocketmc://remote"},args);
        Assert.Null(DesktopActivation.ConsumeAssociation(args));
        var prompt = new ConfirmDialog();
        using var screen = new RemoteControlViewModel(settings,new RemoteControlCoordinator(settings),new RemoteAuthenticationService(),
            new LocalNetworkAddressService(),prompt,discord:service) { DiscordLinkInput=raw! };
        await screen.LinkDiscordCommand.ExecuteAsync(null);
        Assert.True(screen.IsDiscordLinked); Assert.Empty(screen.DiscordLinkInput); Assert.Single(bot.Calls);
        Assert.Contains(User, prompt.Last); Assert.Contains(new Uri(First).Host, prompt.Last); Assert.DoesNotContain(Synthetic,prompt.Last);
        Assert.False(screen.EnableDiscordNotifications);
        await screen.UnlinkDiscordCommand.ExecuteAsync(null);
        Assert.False(screen.IsDiscordLinked); Assert.Empty(store.Values); Assert.Single(bot.Calls);
    }

    private sealed class ConfirmDialog : IDialogService
    {
        public string Last = "";
        public Task<DialogResult> ShowDialogAsync(string title, string message, DialogType type=DialogType.Information, bool showCancel=false,
            string? primaryButtonText=null, string? secondaryButtonText=null, string? cancelButtonText=null, string? linkText=null, string? linkUrl=null)
        { Last=message; return Task.FromResult(DialogResult.Yes); }
        public void ShowMessage(string t,string m,DialogType k=DialogType.Information)=>throw new NotSupportedException();
        public Task<string?> OpenFolderDialogAsync(string t)=>throw new NotSupportedException();
        public Task<string?> OpenFileDialogAsync(string t,string filter="")=>throw new NotSupportedException();
        public Task<string[]> OpenFilesDialogAsync(string t,string filter="")=>throw new NotSupportedException();
        public Task<(string? Username,string? Password)> PromptCredentialsAsync(string t,string m,bool u,bool p)=>throw new NotSupportedException();
        public Task ShowProgressDialogAsync(string t,string m,Func<IProgress<double>,Task> f)=>throw new NotSupportedException();
        public Task ShowProgressDialogAsync(string t,string m,Func<IProgress<ProgressDialogUpdate>,Task> f)=>throw new NotSupportedException();
    }

    private sealed class Store : ISecretStore
    {
        public readonly Dictionary<string,string> Values = new();
        public Task SetAsync(string key,string value){Values[key]=value;return Task.CompletedTask;}
        public Task<string?> GetAsync(string key)=>Task.FromResult(Values.GetValueOrDefault(key));
        public Task DeleteAsync(string key){Values.Remove(key);return Task.CompletedTask;}
    }
    private sealed class FakeBot : HttpMessageHandler
    {
        public List<(string Url,HttpMethod Method,string Auth,string Payload)> Calls = new();
        public HttpStatusCode Status = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            Calls.Add((req.RequestUri!.AbsoluteUri, req.Method, req.Headers.Authorization!.ToString(), await req.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(Status);
        }
    }
}
