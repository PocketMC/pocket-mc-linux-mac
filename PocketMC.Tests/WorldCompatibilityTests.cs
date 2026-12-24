using System.IO.Compression;
using PocketMC.App.ViewModels.Settings;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;

public sealed class WorldCompatibilityTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("pmc-world-routing-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Theory]
    [InlineData(EngineType.Paper,"")]
    [InlineData(EngineType.Bedrock,"worlds")]
    [InlineData(EngineType.PocketMine,"worlds")]
    public async Task SelectedAndConfiguredWorldsUseTheCorrectEngineDirectory(EngineType engine, string parent)
    {
        var instance = new ServerInstance { Path = root, EngineType = engine };
        File.WriteAllText(Path.Combine(root,"server.properties"),"level-name=Survival Zoo\n");
        string Add(string name)
        {
            var dir = Path.Combine(root, parent, name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir,"level.dat"),name);
            return dir;
        }
        string selected = Add("Survival Zoo"), second = Add("Creative");
        Add("plugins");
        Directory.CreateDirectory(Path.Combine(Add("Survival Zoo_nether"),"DIM-1"));
        Assert.Equal(selected, WorldManager.ResolveWorldDirectory(root, engine));
        var vm = new SettingsWorldVM(() => { });
        vm.SetInstance(instance);
        Assert.Equal("Survival Zoo",vm.LevelName);
        Assert.Contains("Creative", vm.AvailableWorlds);
        if (engine == EngineType.Paper) Assert.DoesNotContain("Survival Zoo_nether",vm.AvailableWorlds);
        vm.SelectedWorldChoice = "Creative";
        Assert.Equal("Creative",vm.LevelName);
        Assert.Contains("Creative",vm.WorldSizeText);
        Assert.Equal(selected, WorldManager.ResolveWorldDirectory(root, engine)); // draft choice doesn't overwrite saved props
        string zip = Path.Combine(root,"map.zip");
        using(var archive=ZipFile.Open(zip,ZipArchiveMode.Create))
        using(var writer = new StreamWriter(archive.CreateEntry("wrapper/map/level.dat").Open())) writer.Write("imported");
        await new WorldManager().ImportWorldZipAsync(zip, second, knownInstanceRoot:root, expectedEngine:engine);
        Assert.Equal("imported", File.ReadAllText(Path.Combine(second,"level.dat")));
        Assert.Equal("Survival Zoo", File.ReadAllText(Path.Combine(selected,"level.dat")));
    }

    [Fact]
    public async Task AmbiguousMapsAndProtectedDestinationsDoNotReplaceAnyWorld()
    {
        string target = Path.Combine(root,"Survival"); Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "level.dat"),"original");
        string zip=Path.Combine(root,"twomaps.zip");
        using (var archive=ZipFile.Open(zip,ZipArchiveMode.Create))
        { archive.CreateEntry("one/level.dat"); archive.CreateEntry("two/level.dat"); }
        var manager=new WorldManager();
        await Assert.ThrowsAsync<InvalidDataException>(()=>manager.ImportWorldZipAsync(zip,target,knownInstanceRoot:root));
        Assert.Equal("original",File.ReadAllText(Path.Combine(target,"level.dat")));
        string existing = Path.Combine(root,"plugins"); Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing,"readme.txt"),"retain");
        await Assert.ThrowsAsync<InvalidDataException>(()=>manager.WipeWorldAsync(root,existing));
        Assert.Equal("retain", File.ReadAllText(Path.Combine(existing,"readme.txt")));
        Assert.Throws<InvalidDataException>(()=>WorldManager.ResolveWorldDirectory(root,EngineType.Paper,"../world"));
    }
}
