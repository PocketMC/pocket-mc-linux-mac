using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;
public sealed class ResourceProfileTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("pmc-resource-profile-").FullName;
    public void Dispose()=>Directory.Delete(root,true);
    [Fact]
    public async Task DisabledResourcePacksAndProviderProvenanceSurviveDesktopRestartWithoutSendingFiles()
    {
        var instance=new ServerInstance{Path=root,EngineType=EngineType.Paper};
        var profile=new JavaResourcePackProfile("https://example.org/pack.zip",new string('c',40),"pack.zip","Textures","Modrinth","project","version");
        await JavaResourcePackProfile.SaveWithPropertiesAsync(instance,new[]{"resource-pack="},profile with { IsEnabled=false },"","");
        var disabled=JavaResourcePackProfile.Read(root,"","");
        Assert.NotNull(disabled);Assert.False(disabled.IsEnabled);Assert.Equal("version",disabled.VersionId);
        var enabled=disabled with{IsEnabled=true};
        await JavaResourcePackProfile.SaveWithPropertiesAsync(instance,new[]{"resource-pack="+enabled.DownloadUrl},enabled,enabled.DownloadUrl,enabled.Sha1Hash);
        Assert.True(JavaResourcePackProfile.Read(root,enabled.DownloadUrl,enabled.Sha1Hash)!.IsEnabled);
        Assert.Contains("pack.zip",File.ReadAllText(Path.Combine(root,"server.properties")));
        await JavaResourcePackProfile.SaveWithPropertiesAsync(instance,new[]{"resource-pack="},null,"","");
        Assert.Null(JavaResourcePackProfile.Read(root,"",""));
        Assert.False(File.Exists(Path.Combine(root,"resourcepack_manifest.json")));
    }
    [Fact]
    public void SourceDerivedFromOfficialCdnOnlyAndManualAddressDoesNotInheritProvenance()
    {
        var mr=JavaResourcePackProfile.Read(root,"https://cdn.modrinth.com/data/cats/versions/v1/texture.zip","")!;
        Assert.Equal("cats",mr.ProjectId);Assert.Equal("v1",mr.VersionId);
        Assert.Null(JavaResourcePackProfile.Read(root,"https://elsewhere.example/data/cats/versions/v1/texture.zip","")!.Provider);
    }
}
