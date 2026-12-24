using System.Runtime.InteropServices;

namespace PocketMC.Infrastructure.Services;

public static class EnginePlatform
{
    public static string PocketMinePhpVersion(string? version) =>
        version?.Trim().TrimStart('v', 'V').Split('.')[0] switch { "4" => "8.0", "6" => "8.3", _ => "8.2" };

    public static bool SupportsBedrockHost(bool linux, Architecture architecture)
        => linux && architecture == Architecture.X64;

    public static bool IsOfficialBedrockSupported => SupportsBedrockHost(OperatingSystem.IsLinux(), RuntimeInformation.OSArchitecture);

    public static void RequireBedrockHost()
    {
        if (!IsOfficialBedrockSupported)
            throw new PlatformNotSupportedException("The official Bedrock Dedicated Server requires Linux x64. Choose PocketMine or Pumpkin for a different Bedrock-compatible engine.");
    }
}
