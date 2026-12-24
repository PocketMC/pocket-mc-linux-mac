using System;
using System.IO;
using System.Threading.Tasks;
using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;
using Xunit;

namespace PocketMC.Tests
{
    public class PlayerListTests : IDisposable
    {
        private readonly string _testTempDir;
        private readonly SettingsService _settingsService;
        private readonly ConsoleLogService _logService;
        private readonly PlayerService _playerService;

        public PlayerListTests()
        {
            _testTempDir = Path.Combine(Path.GetTempPath(), "PlayerListTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_testTempDir);

            _settingsService = new SettingsService(_testTempDir);
            _settingsService.Settings.CustomDataRoot = _testTempDir;
            _settingsService.Load();

            _logService = new ConsoleLogService(_settingsService);
            _playerService = new PlayerService(_settingsService, _logService);
        }

        public void Dispose()
        {
            _playerService.Dispose();
            try
            {
                if (Directory.Exists(_testTempDir))
                {
                    Directory.Delete(_testTempDir, true);
                }
            }
            catch { }
        }

        [Fact]
        public async Task KnownBedrockXuidKeepsBanAfterRenameAndDoesNotKickUnrelatedNamesake()
        {
            var bans=new BanSidecarService();
            string prefix="[2026-12-23 09:30:00:000 INFO] Player connected: ";
            Assert.Null(await bans.GetReconnectKickAsync(_testTempDir,prefix+"Original, xuid: 101"));
            await bans.AddBanAsync(_testTempDir,"Original","test reason");
            Assert.Equal("kick \"Renamed Player\" test reason",await bans.GetReconnectKickAsync(_testTempDir,prefix+"Renamed Player, xuid: 101"));
            Assert.Null(await bans.GetReconnectKickAsync(_testTempDir,prefix+"Original, xuid: 102"));
            Assert.Null(await bans.GetReconnectKickAsync(_testTempDir,"[CHAT] user: Player connected: Original, xuid: 101"));
        }

        [Fact]
        public async Task BedrockWritesNativeAllowlistAndOnlyUsesObservedOperatorIds()
        {
            var i=new ServerInstance{Slug="bedrock",EngineType=EngineType.Bedrock,Path=Path.Combine(_settingsService.GetInstancesDirectory(),"bedrock")};
            Directory.CreateDirectory(i.Path);
            await _playerService.AddWhitelistAsync(i,"Two Words");
            string allow=File.ReadAllText(Path.Combine(i.Path,"allowlist.json"));
            Assert.Contains("Two Words",allow); Assert.DoesNotContain("xuid",allow); Assert.False(File.Exists(Path.Combine(i.Path,"whitelist.json")));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>_playerService.AddOpAsync(i,"Two Words"));
            _logService.WriteLog(i.Slug,"[2026-12-23 09:30:00:000 INFO] Player connected: Two Words, xuid: 253123456789, pfid: example");
            Assert.Contains("Two Words",await _playerService.GetOnlinePlayersAsync(i));
            await _playerService.AddOpAsync(i,"Two Words");
            Assert.Contains("253123456789",File.ReadAllText(Path.Combine(i.Path,"permissions.json")));
            Assert.Contains("Two Words",await _playerService.GetOpsAsync(i));
            await _playerService.RemoveOpAsync(i,"Two Words"); Assert.Empty(await _playerService.GetOpsAsync(i));
            _logService.ClearLogs(i.Slug); Assert.Empty(await _playerService.GetOnlinePlayersAsync(i));
        }
        [Fact]
        public async Task ModernJavaOfflineBanRoundTripsWithoutReplacingOtherRows()
        {
            var i=new ServerInstance{Slug="j",Path=_testTempDir};
            File.WriteAllText(Path.Combine(i.Path,"server.properties"),"online-mode=false");
            await OfflinePlayerBanStore.ChangeAsync(i,"Notch","test ban",true,_playerService);
            var path=Path.Combine(i.Path,"banned-players.json");
            Assert.Contains("b50ad385-829d-3141-a216-7e7d7539ba7f",File.ReadAllText(path));
            await OfflinePlayerBanStore.ChangeAsync(i,"Alex","other",true,_playerService);
            await OfflinePlayerBanStore.ChangeAsync(i,"Notch",null,false,_playerService);
            Assert.DoesNotContain("Notch",File.ReadAllText(path)); Assert.Contains("Alex",File.ReadAllText(path));
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task JavaPlayerSync_SavesOpsAndWhitelistJson()
        {
            var instance = new ServerInstance
            {
                Id = Guid.NewGuid(),
                Name = "Java Server",
                Slug = "java-server",
                Path = Path.Combine(_settingsService.GetInstancesDirectory(), "java-server"),
                EngineType = EngineType.VanillaJava,
                EngineVersion = "1.20"
            };
            Directory.CreateDirectory(instance.Path);

            await File.WriteAllTextAsync(Path.Combine(instance.Path,"server.properties"), "online-mode=false");
            // Add Op
            await _playerService.AddOpAsync(instance, "Sahaj");
            var ops = await _playerService.GetOpsAsync(instance);
            Assert.Single(ops);
            Assert.Equal("Sahaj", ops[0]);

            // Add Whitelist
            await _playerService.AddWhitelistAsync(instance, "Sahaj");
            var whitelisted = await _playerService.GetWhitelistAsync(instance);
            Assert.Single(whitelisted);
            Assert.Equal("Sahaj", whitelisted[0]);

            // Remove Op
            await _playerService.RemoveOpAsync(instance, "Sahaj");
            ops = await _playerService.GetOpsAsync(instance);
            Assert.Empty(ops);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task PocketMinePlayerSync_SavesOpsAndWhitelistTxt()
        {
            var instance = new ServerInstance
            {
                Id = Guid.NewGuid(),
                Name = "PHP Server",
                Slug = "php-server",
                Path = Path.Combine(_settingsService.GetInstancesDirectory(), "php-server"),
                EngineType = EngineType.PocketMine,
                EngineVersion = "5.0"
            };
            Directory.CreateDirectory(instance.Path);

            // Add Op
            await _playerService.AddOpAsync(instance, "GamerPHP");
            var ops = await _playerService.GetOpsAsync(instance);
            Assert.Single(ops);
            Assert.Equal("GamerPHP", ops[0]);

            // Add Whitelist
            await _playerService.AddWhitelistAsync(instance, "GamerPHP");
            var whitelisted = await _playerService.GetWhitelistAsync(instance);
            Assert.Single(whitelisted);
            Assert.Equal("GamerPHP", whitelisted[0]);
        }

        [Fact]
        [Trait("Category", "Unit")]
        public async Task ActivePlayerTracking_DetectsJoinAndLeaveFromLogs()
        {
            var instance = new ServerInstance
            {
                Id = Guid.NewGuid(),
                Name = "Track Server",
                Slug = "track-server",
                Path = Path.Combine(_settingsService.GetInstancesDirectory(), "track-server"),
                EngineType = EngineType.VanillaJava,
                EngineVersion = "1.20"
            };
            Directory.CreateDirectory(instance.Path);

            // Simulate log lines
            _logService.WriteLog(instance.Slug, "[23:59:59] [Server thread/INFO]: PlayerOne joined the game");
            _logService.WriteLog(instance.Slug, "[23:59:59] [Server thread/INFO]: PlayerTwo joined the game");

            var online = await _playerService.GetOnlinePlayersAsync(instance);
            Assert.Equal(2, online.Count);
            Assert.Contains("PlayerOne", online);
            Assert.Contains("PlayerTwo", online);

            // Simulate leave
            _logService.WriteLog(instance.Slug, "[23:59:59] [Server thread/INFO]: PlayerOne left the game");
            online = await _playerService.GetOnlinePlayersAsync(instance);
            Assert.Single(online);
            Assert.Equal("PlayerTwo", online[0]);
        }
    }
}
