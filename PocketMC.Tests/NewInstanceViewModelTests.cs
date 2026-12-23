using System;
using System.IO;
using System.Threading.Tasks;
using PocketMC.App.ViewModels;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using Xunit;

namespace PocketMC.Tests
{
    public class FakeJavaService : IJavaService
    {
        public bool ProvisionCalled { get; private set; }
        public Task<string> GetJavaExecutablePathAsync(string version) => Task.FromResult("java");
        public Task<bool> ValidateJavaRuntimeAsync(string executablePath, string expectedVersion) => Task.FromResult(true);
        public Task ProvisionJavaRuntimeAsync(string version, IProgress<double>? progress = null)
        {
            ProvisionCalled = true;
            return Task.CompletedTask;
        }
        public Task<bool> IsJavaRuntimeInstalledAsync(string version) => Task.FromResult(true);
        public Task DeleteJavaRuntimeAsync(string version) => Task.CompletedTask;
        public Task RegisterCustomJavaRuntimeAsync(string version, string path) => Task.CompletedTask;
    }

    public class FakePHPService : IPHPService
    {
        public bool ProvisionCalled { get; private set; }
        public Task<string> GetPHPExecutablePathAsync(string version) => Task.FromResult("php");
        public Task<bool> ValidatePHPRuntimeAsync(string executablePath, string expectedVersion) => Task.FromResult(true);
        public Task ProvisionPHPRuntimeAsync(string version, IProgress<double>? progress = null)
        {
            ProvisionCalled = true;
            return Task.CompletedTask;
        }
    }

    [Collection(AvaloniaControlCollection.Name)]

    public class NewInstanceViewModelTests
    {
        [Fact]
        public void NewInstanceViewModel_ValidationRules()
        {
            var instService = new FakeInstanceService();
            var javaService = new FakeJavaService();
            var phpService = new FakePHPService();

            var vm = new NewInstanceViewModel(instService, javaService, phpService);

            // 1. Initial State: Name empty
            vm.Name = "temp";
            vm.Name = "";
            Assert.True(vm.HasErrors);

            // 2. Name too short
            vm.Name = "ab";
            Assert.True(vm.HasErrors);

            // 3. Name with special characters
            vm.Name = "invalid name!";
            Assert.True(vm.HasErrors);

            // 4. Valid name
            vm.Name = "valid-name_123";
            Assert.False(vm.HasErrors);
        }

        [Fact]
        public async Task NewInstanceViewModel_VersionPopulatesBasedOnEngine()
        {
            var instService = new FakeInstanceService();
            var javaService = new FakeJavaService();
            var phpService = new FakePHPService();

            var vm = new NewInstanceViewModel(instService, javaService, phpService);

            // Default VanillaJava
            vm.SelectedEngine = EngineType.VanillaJava;
            await vm.LoadVersionsAsync();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.NotEmpty(vm.Versions);

            // Switch to PocketMine
            vm.SelectedEngine = EngineType.PocketMine;
            await vm.LoadVersionsAsync();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.NotEmpty(vm.Versions);

            // Switch to Bedrock
            vm.SelectedEngine = EngineType.Bedrock;
            await vm.LoadVersionsAsync();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.NotEmpty(vm.Versions);
        }

        [Fact]
        public async Task NewInstanceViewModel_CreateCommandExecution()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "pocketmc_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(Path.Combine(tempDir, "server.jar"), "dummy jar");

            try
            {
                var instService = new FakeInstanceService();
                instService.CreateInstanceDelegate = (name, engine, ver) => Task.FromResult(new ServerInstance
                {
                    Name = name,
                    EngineType = engine,
                    EngineVersion = ver,
                    Path = tempDir,
                    Slug = name
                });

                var javaService = new FakeJavaService();
                var phpService = new FakePHPService();

                var vm = new NewInstanceViewModel(instService, javaService, phpService);

                vm.Name = "valid-server";
                vm.SelectedEngine = EngineType.VanillaJava;
                await vm.LoadVersionsAsync();
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();

                // Cannot create without accepting EULA
                vm.AcceptEula = false;
                Assert.False(vm.CreateInstanceCommand.CanExecute(null));

                // Can create after accepting EULA
                vm.AcceptEula = true;
                Assert.True(vm.CreateInstanceCommand.CanExecute(null));

                // Run create
                await vm.CreateInstanceCommand.ExecuteAsync(null);

                // Check if Java service was provisioned
                Assert.True(javaService.ProvisionCalled);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
            }
        }

        [Fact]
        public void NewInstanceViewModel_ExposesPumpkinNetworkPanelLoaderPickerAndRefreshCommand()
        {
            var instService = new FakeInstanceService();
            var javaService = new FakeJavaService();
            var phpService = new FakePHPService();

            var vm = new NewInstanceViewModel(instService, javaService, phpService);

            vm.ApplyPresetPumpkinCommand.Execute(null);
            Assert.Equal(EngineType.Pumpkin, vm.SelectedEngine);
            Assert.True(vm.ShowPumpkinNetworkPanel);
            Assert.True(vm.ShowPumpkinPlayitCallout);
            Assert.True(vm.PumpkinJavaEnabled);
            Assert.True(vm.PumpkinBedrockEnabled);
            Assert.Equal("19132", vm.PumpkinBedrockPort);
            Assert.Equal("25565", vm.ServerPort);
            Assert.False(vm.IsLoaderVersionPanelVisible);

            vm.SelectedEngine = EngineType.Fabric;
            Assert.False(vm.ShowPumpkinNetworkPanel);
            Assert.True(vm.IsLoaderVersionPanelVisible);

            Assert.NotNull(vm.RefreshVersionsCommand);
            vm.ErrorMessage = "Failed to query versions";
            Assert.True(vm.HasError);
        }
    }
}
