using System;

namespace PocketMC.Core.Services;

public interface IDiscordRpcService : IDisposable
{
    void Initialize();
    void UpdatePresence();
    void SetServerPresence(string serverName, string version, string loader, int playerCount, bool isOnline, DateTime? started = null, string? gameAddress = null);
    void Shutdown();
}
