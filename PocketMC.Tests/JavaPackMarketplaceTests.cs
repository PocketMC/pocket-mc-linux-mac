using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using PocketMC.App.ViewModels;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;
public sealed class JavaPackMarketplaceTests : IDisposable
{
    private readonly string serverRoot = Directory.CreateTempSubdirectory("pocketmc-market-test-").FullName;
    public void Dispose() => Directory.Delete(serverRoot, true);

    private sealed class LiveModrinthFactAttribute : FactAttribute
    {
        public LiveModrinthFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("POCKETMC_TEST_LIVE_MODRINTH") != "1")
                Skip = "Opt in to a real download with POCKETMC_TEST_LIVE_MODRINTH=1.";
        }
    }

    [LiveModrinthFact]
    [Trait("Category", "ProviderSmoke")]
    public async Task LiveModrinthInstallsVerifiedPackIntoDisposableWorldWithoutStartingServer()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PocketMC/LinuxMacPortSmoke");
        var service = new ModrinthService(http);
        var found = await service.SearchAsync("project_type:datapack", "1.21.4", new[] { "datapack" }, query: "VeinMiner");
        Assert.Contains(found, hit => hit.ProjectId == "OhduvhIc");
        var server = new ServerInstance { Path = serverRoot, EngineType = EngineType.Paper, EngineVersion = "1.21.4" };
        await new JavaDataPackMarketplace(http).InstallAsync(server, service, "OhduvhIc");
        Assert.Contains(JavaDataPackLibrary.List(server), e => e.Enabled && e.Name.EndsWith(".zip"));
        Assert.True(File.Exists(Path.Combine(serverRoot, "world", ".pocketmc-datapack-sources.json")));
    }

    private sealed class ModrinthFixture(bool invalidDependency = false, bool resource = false) : HttpMessageHandler
    {
        public List<string> Reads = new();
        public bool Updated { get; set; }
        private readonly Dictionary<string,byte[]> files = new() { ["root"] = Pack("root", false), ["dependency"] = Pack("dependency", invalidDependency) };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            Reads.Add(Uri.UnescapeDataString(url.PathAndQuery));
            var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (url.Host == "cdn.modrinth.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(files[parts.Last()]) });
            if (parts.Last() == "search")
                return Json(new { hits = new[] {new { title = "Crops", slug = "root", project_id = "root" }} });
            if (parts.Length == 3 && parts[1] == "project")
                return Json(new { id = parts[2], slug = parts[2], title = parts[2], project_type = resource ? "resourcepack" : "datapack" });
            string project = parts[1] == "version" ? "dependency" : parts[2];
            var version = new { id = project + ((Updated && project == "root") ? "-v2" : "-v"), project_id = project, name = project, loaders = new[] { "datapack" },
                game_versions = new[] { "1.21.4" }, version_type = "release",
                dependencies = project == "root" ? new[] { new { project_id = "dependency", version_id = "dependency-v", dependency_type = "required" }} : [],
                files = new[] { new { filename = project + ((Updated && project == "root") ? "-2.zip" : ".zip"), url = "https://cdn.modrinth.com/files/" + project, primary = true,
                     hashes = new { sha512 = Convert.ToHexString(SHA512.HashData(files[project])).ToLowerInvariant(), sha1 = Convert.ToHexString(SHA1.HashData(files[project])).ToLowerInvariant() } } } };
            return parts[1] == "version" ? Json(version) : Json(new[] { version });
        }

        private static Task<HttpResponseMessage> Json(object x) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(x) });
        private static byte[] Pack(string name, bool resourceOnly)
        {
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            {
                using (var w = new StreamWriter(zip.CreateEntry("pack.mcmeta").Open())) w.Write("""{"pack":{"description":"Fixture","pack_format":18}}""");
                using var f = new StreamWriter(zip.CreateEntry((resourceOnly ? "assets/" : "data/") + name + "/test.json").Open());
                f.Write("{}");
            }
            return bytes.ToArray();
        }
    }

    [Fact]
    public async Task MarketplaceSearchAndInstallCommandsPromoteVerifiedDependencyTreeAndAreIdempotent()
    {
        var transport = new ModrinthFixture();
        using var http = new HttpClient(transport);
        var provider = new ModrinthService(http);
        var manifest = new AddonManifestService();
        var vm = new MarketplaceViewModel(null!, provider, manifest, new DependencyResolverService(manifest), http);
        var server = new ServerInstance { Path = serverRoot, EngineType = EngineType.Paper, EngineVersion = "1.21.4", Name = "Crops" };
        vm.Initialize(server, "Data packs");
        await vm.SearchCommand.ExecuteAsync(null);
        var row = Assert.Single(vm.SearchResults);
        Assert.True(row.IsDataPack);
        Assert.Contains(transport.Reads, p => p.Contains("project_type:datapack") && p.Contains("categories:datapack"));
        await vm.InstallAddonCommand.ExecuteAsync(row);
        Assert.True(row.IsInstalled, vm.StatusText);
        Assert.Equal(2, JavaDataPackLibrary.List(server).Count);
        Assert.All(JavaDataPackLibrary.List(server), x => Assert.True(x.Enabled));
        Assert.False(Directory.Exists(Path.Combine(serverRoot, "mods")));
        var registry = await File.ReadAllTextAsync(Path.Combine(serverRoot, "world", ".pocketmc-datapack-sources.json"));
        Assert.Contains("dependency-v", registry);
        int downloads = transport.Reads.Count(p => p.StartsWith("/files/"));
        await vm.InstallAddonCommand.ExecuteAsync(row);
        Assert.Equal(downloads, transport.Reads.Count(p => p.StartsWith("/files/")));
    }

    [Fact]
    public async Task ResourceSelectionStagesExactClientUrlAndSha1WithoutWritingWorldFiles()
    {
        var transport = new ModrinthFixture(resource: true);
        using var http = new HttpClient(transport);
        var provider = new ModrinthService(http);
        var manifest = new AddonManifestService();
        var vm = new MarketplaceViewModel(null!, provider, manifest, new DependencyResolverService(manifest), http);
        var server = new ServerInstance { Path = serverRoot, EngineType = EngineType.VanillaJava, EngineVersion = "1.21.4" };
        string? url = null, checksum = null;
        vm.Initialize(server, "Resource packs", (address, sha1) => (url, checksum) = (address, sha1));
        await vm.SearchCommand.ExecuteAsync(null);
        var hit = Assert.Single(vm.SearchResults);
        Assert.True(hit.IsResourcePack);
        await vm.InstallAddonCommand.ExecuteAsync(hit);
        Assert.Equal("https://cdn.modrinth.com/files/root", url);
        Assert.Equal(40, checksum?.Length);
        Assert.Empty(Directory.EnumerateFileSystemEntries(serverRoot));
    }

    [Fact]
    public async Task TrackedUpdateChangesFileNameButKeepsDisabledStateAndNeverOverwritesModifiedBytes()
    {
        var transport = new ModrinthFixture();
        using var http = new HttpClient(transport);
        var instance = new ServerInstance { Path = serverRoot,EngineType=EngineType.Paper,EngineVersion="1.21.4" };
        var api = new ModrinthService(http);
        var market = new JavaDataPackMarketplace(http);
        await market.InstallAsync(instance,api,"root");
        var orig = JavaDataPackLibrary.List(instance).Single(x=>x.Name=="root.zip");
        await JavaDataPackLibrary.SetEnabledAsync(instance,orig,false);
        transport.Updated = true;
        var disabled = JavaDataPackLibrary.List(instance).Single(x=>x.Name=="root.zip");
        var (prior,now) = await market.CheckUpdateAsync(instance,disabled,api);
        Assert.NotEqual(prior.Version,now.Id);
        await market.InstallAsync(instance,api,"root",approvedVersion:now.Id);
        Assert.DoesNotContain(JavaDataPackLibrary.List(instance),x=>x.Name=="root.zip");
        Assert.Contains(JavaDataPackLibrary.List(instance),x=>x.Name=="root-2.zip"&&!x.Enabled);
        string path = Path.Combine(serverRoot,"world","datapacks.disabled","root-2.zip");
        await File.AppendAllTextAsync(path, "user edit");
        var before = await File.ReadAllBytesAsync(path);
        await Assert.ThrowsAsync<IOException>(()=>market.InstallAsync(instance,api,"root",approvedVersion:now.Id));
        Assert.Equal(before,await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task RepairReenablesRequiredPackButPreservesDisabledRoot()
    {
        var fx=new ModrinthFixture();using var http=new HttpClient(fx);var market=new JavaDataPackMarketplace(http);
        var server=new ServerInstance{Path=serverRoot,EngineType=EngineType.Paper,EngineVersion="1.21.4"};
        var api=new ModrinthService(http);await market.InstallAsync(server,api,"root");
        var dep=JavaDataPackLibrary.List(server).Single(x=>x.Name=="dependency.zip");
        await JavaDataPackLibrary.SetEnabledAsync(server,dep,false);
        await market.InstallAsync(server,api,"root"); Assert.True(JavaDataPackLibrary.List(server).Single(x=>x.Name=="dependency.zip").Enabled);
        var primary=JavaDataPackLibrary.List(server).Single(x=>x.Name=="root.zip");
        await JavaDataPackLibrary.SetEnabledAsync(server,primary,false);
        await JavaDataPackLibrary.SetEnabledAsync(server,dep,false);
        await market.InstallAsync(server,api,"root");
        Assert.All(JavaDataPackLibrary.List(server),x=>Assert.False(x.Enabled));
    }

    [Fact]
    public async Task WindowsInstanceManifestCanIdentifyUpdateAndRemovePacksWithoutTouchingUnrelatedEntries()
    {
        var transport = new ModrinthFixture();using var http=new HttpClient(transport);
        var server=new ServerInstance{Path=serverRoot,EngineType=EngineType.Paper,EngineVersion="1.21.4"};
        var api=new ModrinthService(http);var market=new JavaDataPackMarketplace(http);
        await market.InstallAsync(server,api,"root");
        // Import only the Windows-format manifest + actual world from another machine.
        var local=Path.Combine(serverRoot,"world",".pocketmc-datapack-sources.json");
        File.Delete(local);
        var manifest=Path.Combine(serverRoot,"datapack_manifest.json");
        var json=System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(manifest))!;
        json["Entries"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject{["Provider"]="Other",["ProjectId"]="untouched",["FutureField"]="preserve"});
        await File.WriteAllTextAsync(manifest,json.ToJsonString());
        var existing=JavaDataPackLibrary.List(server).Single(p=>p.Name=="root.zip");
        Assert.Equal("root-v",JavaDataPackMarketplace.FindTracked(server,existing)?.Version);
        transport.Updated=true;
        var (_,latest)=await market.CheckUpdateAsync(server,existing,api);
        await market.InstallAsync(server,api,"root",approvedVersion:latest.Id);
        var updated=JavaDataPackLibrary.List(server).Single(p=>p.Name=="root-2.zip");
        await JavaDataPackLibrary.RemoveAsync(server,updated);
        var text=await File.ReadAllTextAsync(manifest);
        Assert.DoesNotContain("root-2.zip",text);Assert.Contains("dependency.zip",text);Assert.Contains("FutureField",text);
        Assert.Null(JavaDataPackMarketplace.FindTracked(server,updated));
    }

    [Fact]
    public async Task DifferentFilenameCannotDuplicateInstalledPackIdentity()
    {
        var transport = new ModrinthFixture();
        using var http = new HttpClient(transport);
        var server = new ServerInstance { Path=serverRoot,EngineType=EngineType.Paper,EngineVersion="1.21.4" };
        await new JavaDataPackMarketplace(http).InstallAsync(server,new ModrinthService(http),"root");
        var copy=Path.Combine(serverRoot,"renamed.zip");
        File.Copy(Path.Combine(serverRoot,"world","datapacks","root.zip"),copy);
        await Assert.ThrowsAsync<IOException>(()=>JavaDataPackLibrary.ImportAsync(server,copy));
        Assert.Equal(2,JavaDataPackLibrary.List(server).Count);
    }

    [Fact]
    public async Task InvalidRequiredArchiveLeavesWorldAndRegistryUntouched()
    {
        using var http = new HttpClient(new ModrinthFixture(invalidDependency: true));
        var instance = new ServerInstance { Path = serverRoot, EngineType = EngineType.Paper, EngineVersion = "1.21.4" };
        await Assert.ThrowsAsync<InvalidDataException>(() => new JavaDataPackMarketplace(http).InstallAsync(instance, new ModrinthService(http), "root"));
        Assert.False(Directory.Exists(Path.Combine(serverRoot, "world")));
        Assert.Empty(Directory.GetDirectories(serverRoot, ".pocketmc-pack-install-*"));
    }
}
