using System.IO.Compression;
using PocketMC.App.ViewModels.Settings;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;
public sealed class JavaDataPackTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private readonly ServerInstance server;
    public JavaDataPackTests()
    {
        server = new() { Path = root, EngineType = EngineType.VanillaJava };
        File.WriteAllText(Path.Combine(root, "server.properties"), "level-name=My World");
    }
    public void Dispose() => Directory.Delete(root, true);
    private string MakePack(bool hasData = true)
    {
        string path = Path.Combine(root, "recipes.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var w = new StreamWriter(zip.CreateEntry("pack.mcmeta").Open())) w.Write("""{"pack":{"description":"Local","pack_format":18}}""");
        if (hasData) using (var w = new StreamWriter(zip.CreateEntry("data/demo/functions/test.mcfunction").Open())) w.Write("say hi");
        return path;
    }
    [Fact]
    public async Task SettingsImportsFiltersDisablesEnablesAndRemovesSelectedPack()
    {
        var dialogs = new Dialogs { File = MakePack() };
        bool running = false;
        var vm = new SettingsAddonsVM(dialogs, () => {}, isRunningCheck: () => running);
        vm.SetInstance(server);
        Assert.True(vm.SupportsJavaDataPacks);
        await vm.ImportJavaDataPackCommand.ExecuteAsync(null);
        var first = Assert.Single(vm.JavaDataPacks);
        Assert.True(first.Enabled);
        Assert.True(File.Exists(Path.Combine(root, "My World", "datapacks", first.Name)));
        vm.JavaPackFilter = "no match";
        Assert.Empty(vm.JavaDataPacks);
        vm.JavaPackFilter = "RECIP";
        vm.SelectedJavaDataPack = Assert.Single(vm.JavaDataPacks);
        running = true;
        await vm.ToggleJavaDataPackCommand.ExecuteAsync(null);
        Assert.True(vm.SelectedJavaDataPack!.Enabled);
        running = false;
        await vm.ToggleJavaDataPackCommand.ExecuteAsync(null);
        vm.SelectedJavaDataPack = Assert.Single(vm.JavaDataPacks);
        Assert.False(vm.SelectedJavaDataPack.Enabled);
        Assert.True(File.Exists(Path.Combine(root, "My World", "datapacks.disabled", first.Name)));
        await vm.ToggleJavaDataPackCommand.ExecuteAsync(null);
        vm.SelectedJavaDataPack = Assert.Single(vm.JavaDataPacks);
        Assert.True(vm.SelectedJavaDataPack.Enabled);
        dialogs.Accept = false;
        await vm.RemoveJavaDataPackCommand.ExecuteAsync(null);
        Assert.Single(vm.JavaDataPacks);
        dialogs.Accept = true;
        await vm.RemoveJavaDataPackCommand.ExecuteAsync(null);
        Assert.Empty(vm.JavaDataPacks);
    }
    [Fact]
    public async Task NoOverwriteIfDisabledOrCorrupt()
    {
        string path = MakePack();
        await JavaDataPackLibrary.ImportAsync(server, path);
        await JavaDataPackLibrary.SetEnabledAsync(server, Assert.Single(JavaDataPackLibrary.List(server)), false);
        await Assert.ThrowsAsync<IOException>(() => JavaDataPackLibrary.ImportAsync(server, path));
        File.Delete(path);
        var invalid = Path.Combine(root, "resources.zip");
        File.Move(MakePack(hasData: false), invalid);
        await Assert.ThrowsAsync<InvalidDataException>(() => JavaDataPackLibrary.ImportAsync(server, invalid));
        Assert.False(Assert.Single(JavaDataPackLibrary.List(server)).Enabled);
    }

    [Fact]
    public void ExternalPackCanBeConfiguredAndClearedWithoutLeavingPlayersForcedToLoadIt()
    {
        var props = new Dictionary<string, string> { ["motd"] = "my server" };
        Assert.True(ServerResourcePackProperties.TryApply(props, @"https\://cdn.example/test.zip", new string('A', 40), true, out _));
        Assert.Equal("https://cdn.example/test.zip", props["resource-pack"]);
        Assert.Equal(new string('a', 40), props["resource-pack-sha1"]);
        Assert.Equal("true", props["require-resource-pack"]);
        Assert.False(ServerResourcePackProperties.TryApply(props, "file:///invalid.zip", "", false, out _));
        Assert.Equal("https://cdn.example/test.zip", props["resource-pack"]);
        Assert.True(ServerResourcePackProperties.TryApply(props, "", "old hash", true, out _));
        Assert.Equal("", props["resource-pack"]);
        Assert.Equal("", props["resource-pack-sha1"]);
        Assert.Equal("false", props["require-resource-pack"]);
        Assert.Equal("my server", props["motd"]);
    }

    private sealed class Dialogs : IDialogService
    {
        public string? File; public bool Accept;
        public void ShowMessage(string t, string m, DialogType type = DialogType.Information) {}
        public Task<DialogResult> ShowDialogAsync(string title, string message, DialogType type = DialogType.Information,
            bool showCancel = false, string? primaryButtonText = null, string? secondaryButtonText = null,
            string? cancelButtonText = null, string? linkText = null, string? linkUrl = null) => Task.FromResult(Accept ? DialogResult.Yes : DialogResult.Cancel);
        public Task<string?> OpenFolderDialogAsync(string t) => throw new NotSupportedException();
        public Task<string?> OpenFileDialogAsync(string t, string filter = "") => Task.FromResult(File);
        public Task<string[]> OpenFilesDialogAsync(string t, string filter = "") => Task.FromResult<string[]>(File == null ? [] : [File]);
        public Task<(string? Username, string? Password)> PromptCredentialsAsync(string t, string m, bool u, bool p) => throw new NotSupportedException();
        public Task ShowProgressDialogAsync(string t, string m, Func<IProgress<double>, Task> action) => throw new NotSupportedException();
        public Task ShowProgressDialogAsync(string t, string m, Func<IProgress<ProgressDialogUpdate>, Task> action) => throw new NotSupportedException();
    }
}
