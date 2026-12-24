using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PocketMC.App.ViewModels;
using PocketMC.Core.Models;
using PocketMC.Core.Services;
using Xunit;

namespace PocketMC.Tests
{
    public class FakeConsoleLogService : IConsoleLogService
    {
        public List<string> Logs { get; } = new();
        public event Action<string, string>? LogReceived;
        public event Action<string>? LogsCleared;

        public void WriteLog(string slug, string line)
        {
            Logs.Add(line);
            LogReceived?.Invoke(slug, line);
        }

        public IReadOnlyList<string> GetLogs(string slug) => Logs;
        public IReadOnlyList<string> SearchLogs(string slug, string query) => Logs.Where(l => l.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        public void ClearLogs(string slug)
        {
            Logs.Clear();
            LogsCleared?.Invoke(slug);
        }

        public void TriggerLogReceived(string slug, string line)
        {
            LogReceived?.Invoke(slug, line);
        }
    }

    [Collection(AvaloniaControlCollection.Name)]

    public class ServerConsoleViewModelTests
    {
        [Fact]
        public void ConsoleBurstBoundsDisplayedRowsAndCoalescesNotifications()
        {
            var instance = new ServerInstance { Name = "Test", Slug = "test" };
            var source = new FakeConsoleLogService();
            var instances = new FakeInstanceService(); instances.Instances.Add(instance);
            using var vm = new ServerConsoleViewModel(instances, source, new FakeProcessRunner());
            vm.Initialize(instance);
            int notifications = 0; vm.LogLines.CollectionChanged += (_, _) => notifications++;
            for (int i = 0; i < 20000; i++) source.TriggerLogReceived("test", $"row {i}");
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.Equal(1000, vm.LogLines.Count);
            Assert.Equal("row 19000", vm.LogLines[0].Text);
            Assert.Equal("row 19999", vm.LogLines[^1].Text);
            Assert.InRange(notifications, 1, 2);
        }

        [Fact]
        public void LeavingConsoleStopsDisplayUpdatesAndReturningResynchronizesWithoutStoppingServer()
        {
            var inst = new ServerInstance { Name = "Test", Slug = "test" };
            var instances = new FakeInstanceService(); instances.Instances.Add(inst);
            var logs = new FakeConsoleLogService();
            var runner = new FakeProcessRunner(); runner.RunningInfo[inst.Slug] = (42, "Running");
            using var vm = new ServerConsoleViewModel(instances, logs, runner);
            vm.Initialize(inst);
            vm.SetRouteActive(false);
            logs.WriteLog(inst.Slug, "while-away");
            Assert.DoesNotContain(vm.LogLines, l => l.Text == "while-away");
            vm.SetRouteActive(true);
            vm.SetRouteActive(true);
            Assert.Single(vm.LogLines.Where(l => l.Text == "while-away"));
            Assert.Equal((42, "Running"), runner.RunningInfo[inst.Slug]);
        }

        [Fact]
        public async Task SelectingArchivedSessionMakesConsoleReadOnlyAndLeavesCurrentLogUntouched()
        {
            var dir=Directory.CreateTempSubdirectory("pocket-console-choice-");
            try
            {
                var logs=Directory.CreateDirectory(Path.Combine(dir.FullName,"logs"));
                File.WriteAllText(Path.Combine(logs.FullName,"pocketmc-last-session.log"),"previous session\n");
                var i=new ServerInstance { Name="Server",Slug="example",Path=dir.FullName, EngineType=EngineType.Bedrock };
                var instances=new FakeInstanceService(); instances.Instances.Add(i);
                var source=new FakeConsoleLogService(); source.Logs.Add("current");
                var runner=new FakeProcessRunner(); runner.RunningInfo[i.Slug]=(1,"Running");
                using var vm=new ServerConsoleViewModel(instances,source,runner);
                vm.Initialize(i); vm.CommandInput="allowl";
                Assert.Contains(vm.Suggestions,s=>s.DisplayText=="allowlist");
                Assert.NotNull(vm.AcceptSuggestion()); Assert.StartsWith("allowlist",vm.CommandInput);
                Assert.Contains("Previous session",vm.SessionChoices);
                vm.SelectedSession="Previous session"; Assert.False(vm.CanSendToLive);
                vm.CommandInput="ignored"; await vm.SendCommandCommand.ExecuteAsync(null);
                Assert.Equal("ignored",vm.CommandInput);
                for(var n=0;n<50 && !vm.LogLines.Any(l=>l.Text=="previous session");n++)
                { await Task.Delay(10); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
                Assert.Contains(vm.LogLines,l=>l.Text=="previous session");
                source.TriggerLogReceived(i.Slug,"new live line");
                Assert.DoesNotContain(vm.LogLines,l=>l.Text=="new live line");
                vm.SelectedSession="Latest session"; Assert.True(vm.CanSendToLive);
                Assert.Contains(vm.LogLines,l=>l.Text=="current");
            } finally { dir.Delete(true); }
        }
        [Fact]
        public void ServerConsoleViewModel_ReceivesLogsForSelectedInstance()
        {
            var instService = new FakeInstanceService();
            var inst1 = new ServerInstance { Name = "Server 1", Slug = "server-1" };
            var inst2 = new ServerInstance { Name = "Server 2", Slug = "server-2" };
            instService.Instances.Add(inst1);
            instService.Instances.Add(inst2);

            var logService = new FakeConsoleLogService();
            var processRunner = new FakeProcessRunner();

            using var vm = new ServerConsoleViewModel(instService, logService, processRunner);
            vm.SelectedInstance = inst1;

            // Trigger log for inst1 (selected)
            logService.TriggerLogReceived("server-1", "Inst 1 Log Message");
            // Trigger log for inst2 (not selected)
            logService.TriggerLogReceived("server-2", "Inst 2 Log Message");

            try { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); } catch { }

            Assert.Contains(vm.LogLines, l => l.Text == "Inst 1 Log Message");
            Assert.DoesNotContain(vm.LogLines, l => l.Text == "Inst 2 Log Message");
        }

        [Fact]
        public void ServerConsoleViewModel_AppliesSearchFilter()
        {
            var instService = new FakeInstanceService();
            var inst = new ServerInstance { Name = "Server 1", Slug = "server-1" };
            instService.Instances.Add(inst);

            var logService = new FakeConsoleLogService();
            logService.Logs.Add("Error in module A");
            logService.Logs.Add("Normal output B");
            logService.Logs.Add("Error in module C");

            var processRunner = new FakeProcessRunner();

            using var vm = new ServerConsoleViewModel(instService, logService, processRunner);
            vm.SelectedInstance = inst;

            Assert.Equal(3, vm.LogLines.Count);

            // Filter for "Error"
            vm.SearchQuery = "Error";
            Assert.Equal(2, vm.LogLines.Count);
            Assert.All(vm.LogLines, l => Assert.Contains("Error", l.Text));
        }

        [Fact]
        public async Task ServerConsoleViewModel_CommandHistoryCycling()
        {
            var instService = new FakeInstanceService();
            var inst = new ServerInstance { Name = "Server 1", Slug = "server-1" };
            instService.Instances.Add(inst);

            var logService = new FakeConsoleLogService();
            var processRunner = new FakeProcessRunner();

            processRunner.RunningInfo[inst.Slug]=(1,"Running");
            using var vm = new ServerConsoleViewModel(instService, logService, processRunner);
            vm.SelectedInstance = inst;

            // Send 3 commands
            vm.CommandInput = "command 1";
            await vm.SendCommandCommand.ExecuteAsync(null);

            vm.CommandInput = "command 2";
            await vm.SendCommandCommand.ExecuteAsync(null);

            vm.CommandInput = "command 3";
            await vm.SendCommandCommand.ExecuteAsync(null);

            // Cycle history up
            Assert.Equal("command 3", vm.CycleHistory(true));
            Assert.Equal("command 2", vm.CycleHistory(true));
            Assert.Equal("command 1", vm.CycleHistory(true));

            // Cycle history down
            Assert.Equal("command 2", vm.CycleHistory(false));
            Assert.Equal("command 3", vm.CycleHistory(false));
            Assert.Equal("", vm.CycleHistory(false));
        }

        [Fact]
        public async Task ServerConsoleViewModel_CopyLogsAsync_SetsCopiedFeedbackState()
        {
            var instService = new FakeInstanceService();
            var inst = new ServerInstance { Name = "Server 1", Slug = "server-1" };
            instService.Instances.Add(inst);

            var logService = new FakeConsoleLogService();
            logService.Logs.Add("Line 1");
            logService.Logs.Add("Line 2");

            var processRunner = new FakeProcessRunner();

            using var vm = new ServerConsoleViewModel(instService, logService, processRunner);
            vm.SelectedInstance = inst;

            string copiedText = "";
            PocketMC.App.Services.AppClipboard.OverrideHandler = text =>
            {
                copiedText = text;
                return Task.FromResult(true);
            };

            try
            {
                Assert.Equal("Copy Logs", vm.CopyButtonText);
                Assert.False(vm.IsCopied);

                await vm.CopyLogsAsync();

                Assert.Contains("Line 1", copiedText);
                Assert.Contains("Line 2", copiedText);
                Assert.Equal("Copied!", vm.CopyButtonText);
                Assert.True(vm.IsCopied);
            }
            finally
            {
                PocketMC.App.Services.AppClipboard.OverrideHandler = null;
            }
        }
    }
}
