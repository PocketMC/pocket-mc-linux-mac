using PocketMC.Core.Models;
namespace PocketMC.Core.Services;
public interface IPlayerIdentityResolver
{
    Task<string> ResolveInstanceUuidAsync(ServerInstance instance, string name);
}
