using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;
public sealed class PackCompanionTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("pmc-companions-").FullName;
    public void Dispose() => Directory.Delete(root,true);
    private sealed class Fixture : HttpMessageHandler, IAddonProvider
    {
        public string Name => "Modrinth";
        public Dictionary<string,byte[]> Files = new() {["crops"]=Zip(("pack.mcmeta","{\"pack\":{}}"),("data/test/item.json","{}")),
           ["helper"]=Zip(("fabric.mod.json","{\"schemaVersion\":1,\"id\":\"helper\",\"environment\":\"*\"}")),
           ["textures"]=Zip(("pack.mcmeta","{\"pack\":{}}"),("assets/test/item.json","{}")) };
        private static byte[] Zip(params (string Key,string Value)[] items)
        {
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes,ZipArchiveMode.Create,true))
                foreach(var p in items) { using var w = new StreamWriter(zip.CreateEntry(p.Key).Open()); w.Write(p.Value); }
            return bytes.ToArray();
        }
        public Task<MarketplaceProjectInfo?> GetProjectInfoAsync(string id) => Task.FromResult<MarketplaceProjectInfo?>(
          new(){Id=id,Title=id,ProjectType=id switch {"crops"=>"datapack","textures"=>"resourcepack",_=>"mod"}});
        public Task<MarketplaceVersion?> GetLatestVersionAsync(string id,string mc,string loader)=>GetLatestVersionAsync(id,mc,new[]{loader});
        public Task<MarketplaceVersion?> GetLatestVersionAsync(string id,string mc,IReadOnlyList<string> loaders)
           => Task.FromResult<MarketplaceVersion?>(id=="helper" && loaders.Contains("datapack") ? null : Version(id));
        public Task<MarketplaceVersion?> GetVersionByIdAsync(string id)=>Task.FromResult<MarketplaceVersion?>(Version(id.Split('-')[0]));
        private MarketplaceVersion Version(string id) => new() {
          Id = id+"-v1", Name=id,ProjectId=id,ProjectTitle=id,FileName=id+(id=="helper"?".jar":".zip"),
          GameVersions=["1.21.4"],Loaders=id=="helper"?["fabric"]:id=="crops"?["datapack"]:[],DownloadUrl="https://files.example/"+id,
          Hash=Convert.ToHexString(SHA512.HashData(Files[id])),HashType="sha512",Sha1Hash=Convert.ToHexString(SHA1.HashData(Files[id])),
          Dependencies=id=="crops"? [new(){ProjectId="helper",Type=DependencyType.Required},new(){ProjectId="textures",Type=DependencyType.Required}]:[]
        };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)=>Task.FromResult(
          new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(Files[req.RequestUri!.AbsolutePath.Trim('/')])});
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task TypedCompanionsAreStagedTogetherOnlyWhenApproved(bool approve)
    {
        var instance=new ServerInstance {Path=root,EngineType=EngineType.Fabric,EngineVersion="1.21.4"};
        File.WriteAllText(Path.Combine(root,"server.properties"),"# retain me\nlevel-name=Forest\n");
        var fx=new Fixture(); using var http=new HttpClient(fx); var service=new JavaDataPackMarketplace(http);
        Task<bool> Confirm(IReadOnlyList<PackCompanion> parts)
        { Assert.Equal(new[]{PackComponent.Mod,PackComponent.ResourcePack},parts.Select(p=>p.Kind));return Task.FromResult(approve); }
        var install=service.InstallAsync(instance,fx,"crops",approveCompanions:Confirm);
        if(!approve)
        {
            await Assert.ThrowsAsync<OperationCanceledException>(()=>install);
            Assert.Single(Directory.EnumerateFileSystemEntries(root));
            return;
        }
        Assert.Equal(3,await install);
        Assert.True(File.Exists(Path.Combine(root,"Forest","datapacks","crops.zip")));
        Assert.True(File.Exists(Path.Combine(root,"mods","helper.jar")));
        Assert.Contains("helper-v1", File.ReadAllText(Path.Combine(root,"addon_manifest.json")));
        string props=File.ReadAllText(Path.Combine(root,"server.properties"));
        Assert.Contains("# retain me",props); Assert.Contains("resource-pack=https://files.example/textures",props);
        Assert.Contains("require-resource-pack=true",props);
        Assert.DoesNotContain("textures",Directory.EnumerateFiles(Path.Combine(root,"Forest","datapacks")).Select(Path.GetFileName));
        Assert.Equal(0,await service.InstallAsync(instance,fx,"crops",approveCompanions:Confirm));
    }
    [Fact]
    public async Task UnrelatedResourcePackIsNeverSilentlyReplacedEvenWhenComponentsApproved()
    {
        var instance=new ServerInstance{Path=root,EngineType=EngineType.Fabric,EngineVersion="1.21.4"};
        var props=Path.Combine(root,"server.properties"); File.WriteAllText(props,"resource-pack=https://my.example/current.zip");
        var fx=new Fixture(); using var http=new HttpClient(fx);
        await Assert.ThrowsAsync<IOException>(()=>new JavaDataPackMarketplace(http).InstallAsync(instance,fx,"crops",approveCompanions:_=>Task.FromResult(true)));
        Assert.Single(Directory.EnumerateFileSystemEntries(root)); Assert.Equal("resource-pack=https://my.example/current.zip",File.ReadAllText(props));
    }
}
