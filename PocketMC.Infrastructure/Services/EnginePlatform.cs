using System.Runtime.InteropServices;

namespace PocketMC.Infrastructure.Services;

public static class EnginePlatform
{
    public static bool SupportsBedrockHost(bool linux, Architecture architecture)
        => linux && architecture == Architecture.X64;

    public static bool IsOfficialBedrockSupported => SupportsBedrockHost(OperatingSystem.IsLinux(), RuntimeInformation.OSArchitecture);

    public static void RequireBedrockHost()
    {
        if (!IsOfficialBedrockSupported)
            throw new PlatformNotSupportedException("The official Bedrock Dedicated Server requires Linux x64. Choose PocketMine or Pumpkin for a different Bedrock-compatible engine.");
    }
}
