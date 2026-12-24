using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using PocketMC.Core.Services;
using PocketMC.Infrastructure.Configuration;
using PocketMC.Infrastructure.Utils;

namespace PocketMC.Infrastructure.Services
{
    public sealed record PhpDownloadSpec(
        string Version,
        string Tag,
        string AssetPattern,
        string AssetFileName,
        string FallbackDownloadUrl);

    public class PHPService : IPHPService
    {
        private readonly ISettingsService _settingsService;
        private readonly HttpClient _httpClient;

        public PHPService(ISettingsService settingsService)
        {
            _settingsService = settingsService;
            _httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true });
        }

        public async Task<string> GetPHPExecutablePathAsync(string version)
        {
            var runtimes = _settingsService.Settings.DownloadedRuntimes;
            if (runtimes.TryGetValue("php", out var phpVersions) && phpVersions.TryGetValue(version, out var path))
            {
                var execPath = GetExecutableFromRoot(path);
                if (await ValidatePHPRuntimeAsync(execPath, version))
                {
                    return execPath;
                }
            }

            // On-demand provisioning (D-02)
            await ProvisionPHPRuntimeAsync(version);

            if (runtimes.TryGetValue("php", out phpVersions) && phpVersions.TryGetValue(version, out path))
            {
                return GetExecutableFromRoot(path);
            }

            throw new FileNotFoundException($"Could not provision PHP version {version}.");
        }

        private string GetExecutableFromRoot(string rootPath)
        {
            // First check common path bin/php
            var path1 = Path.Combine(rootPath, "bin", "php");
            if (File.Exists(path1)) return path1;

            // Search recursively for "php" binary
            try
            {
                var files = Directory.GetFiles(rootPath, "php", SearchOption.AllDirectories);
                if (files.Length > 0) return files[0];
            }
            catch
            {
                // Fall through
            }

            return path1;
        }

        public async Task<bool> ValidatePHPRuntimeAsync(string executablePath, string expectedVersion)
        {
            var output = await RuntimeProbe.VersionAsync(executablePath, "-v").ConfigureAwait(false);
            return output is not null && System.Text.RegularExpressions.Regex.IsMatch(output,
                @"\bPHP\s+" + System.Text.RegularExpressions.Regex.Escape(expectedVersion) + @"(?:\.|\s|$)");
        }

        public static PhpDownloadSpec ResolveDownloadSpec(string version, bool isMacOs, Architecture arch)
        {
            string os = isMacOs ? "MacOS" : "Linux";
            string archName = arch switch
            {
                Architecture.X64 => "x86_64",
                Architecture.Arm64 => isMacOs ? "arm64" : "aarch64",
                _ => throw new PlatformNotSupportedException($"Automatic PocketMine PHP provisioning is not available for {arch}.")
            };

            bool isLegacyPm4 = string.Equals(version, "8.0", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(version, "8.1", StringComparison.OrdinalIgnoreCase);

            string majorTagPrefix = isLegacyPm4 ? "pm4-php" : "pm5-php";
            string pmSuffix = isLegacyPm4 ? "PM4" : "PM5";
            string tag = $"{majorTagPrefix}-{version}-latest";
            string assetPattern = $"{os}-{archName}-{pmSuffix}";
            string fileName = isLegacyPm4
                ? $"PHP-{os}-{archName}-{pmSuffix}.tar.gz"
                : $"PHP-{version}-{os}-{archName}-{pmSuffix}.tar.gz";

            string releasesBase = AppConfig.ProviderPhpReleases;
            string directBase = releasesBase.Replace("api.github.com/repos", "github.com", StringComparison.OrdinalIgnoreCase);
            string fallbackUrl = $"{directBase}/download/{tag}/{fileName}";

            return new PhpDownloadSpec(version, tag, assetPattern, fileName, fallbackUrl);
        }

        public string? GetPHPRuntimeDirectory(string version)
        {
            var runtimes = _settingsService.Settings.DownloadedRuntimes;
            if (runtimes.TryGetValue("php", out var phpVersions) &&
                phpVersions.TryGetValue(version, out var configuredPath) &&
                !string.IsNullOrWhiteSpace(configuredPath))
            {
                return Directory.Exists(configuredPath) ? configuredPath : null;
            }

            string managedDir = Path.Combine(_settingsService.GetSettingsDirectory(), "Runtimes", $"php-{version}");
            return Directory.Exists(managedDir) ? managedDir : null;
        }

        public async Task<bool> IsPHPRuntimeInstalledAsync(string version)
        {
            string? dir = GetPHPRuntimeDirectory(version);
            if (string.IsNullOrWhiteSpace(dir))
            {
                return false;
            }

            string execPath = GetExecutableFromRoot(dir);
            if (!await ValidatePHPRuntimeAsync(execPath, version))
            {
                return false;
            }

            var runtimes = _settingsService.Settings.DownloadedRuntimes;
            if (!runtimes.ContainsKey("php"))
            {
                runtimes["php"] = new Dictionary<string, string>();
            }

            if (!runtimes["php"].ContainsKey(version))
            {
                runtimes["php"][version] = dir;
                _settingsService.Save();
            }

            return true;
        }

        public Task DeletePHPRuntimeAsync(string version)
        {
            var root = Path.Combine(_settingsService.GetSettingsDirectory(), "Runtimes");
            var managed = Path.Combine(root, $"php-{version}");
            // The configured path may point at a PHP installation outside PocketMC.
            // Unregister those paths; only delete the canonical application-owned directory.
            if (System.Text.RegularExpressions.Regex.IsMatch(version, @"^\d+\.\d+$") && Directory.Exists(managed)
                && new DirectoryInfo(root).LinkTarget is null && new DirectoryInfo(managed).LinkTarget is null)
                Directory.Delete(managed, true);
            if (_settingsService.Settings.DownloadedRuntimes.TryGetValue("php", out var registered) && registered.Remove(version))
                _settingsService.Save();

            return Task.CompletedTask;
        }

        public async Task ProvisionPHPRuntimeAsync(string version, IProgress<double>? progress = null)
        {
            var runtimes = _settingsService.Settings.DownloadedRuntimes;
            if (runtimes.TryGetValue("php", out var phpVersions) && phpVersions.TryGetValue(version, out var existingPath))
            {
                var execPath = GetExecutableFromRoot(existingPath);
                if (await ValidatePHPRuntimeAsync(execPath, version))
                {
                    progress?.Report(1.0);
                    return;
                }
            }

            var spec = ResolveDownloadSpec(
                version,
                RuntimeInformation.IsOSPlatform(OSPlatform.OSX),
                RuntimeInformation.OSArchitecture);

            string downloadUrl = spec.FallbackDownloadUrl;
            string assetName = spec.AssetFileName;

            try
            {
                var releaseJson = await _httpClient.GetFromJsonAsync<JsonObject>($"{AppConfig.ProviderPhpReleases}/tags/{spec.Tag}");
                var assets = releaseJson?["assets"] as JsonArray;
                if (assets != null)
                {
                    var match = assets.FirstOrDefault(a =>
                        a is JsonObject obj &&
                        obj["name"]?.ToString().Contains(spec.AssetPattern, StringComparison.OrdinalIgnoreCase) == true &&
                        obj["name"]?.ToString().EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) == true &&
                        obj["name"]?.ToString().Contains("symbol", StringComparison.OrdinalIgnoreCase) != true &&
                        obj["name"]?.ToString().Contains("debug", StringComparison.OrdinalIgnoreCase) != true) as JsonObject;

                    string? resolvedUrl = match?["browser_download_url"]?.ToString();
                    string? resolvedName = match?["name"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(resolvedUrl))
                    {
                        downloadUrl = resolvedUrl;
                    }
                    if (!string.IsNullOrWhiteSpace(resolvedName))
                    {
                        assetName = resolvedName;
                    }
                }
            }
            catch
            {
            }

            var downloadsDir = _settingsService.GetDownloadsDirectory();
            Directory.CreateDirectory(downloadsDir);
            var archivePath = Path.Combine(downloadsDir, assetName);

            // Download file
            using (var response = await _httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? -1L;
                using (var downloadStream = await response.Content.ReadAsStreamAsync())
                using (var fs = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true))
                {
                    var buffer = new byte[8192];
                    var totalReadBytes = 0L;
                    var bytesRead = 0;

                    while ((bytesRead = await downloadStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await fs.WriteAsync(buffer, 0, bytesRead);
                        totalReadBytes += bytesRead;

                        if (totalBytes > 0 && progress != null)
                        {
                            progress.Report((double)totalReadBytes / totalBytes);
                        }
                    }
                }
            }

            // Extract
            var runtimesDir = Path.Combine(_settingsService.GetSettingsDirectory(), "Runtimes", $"php-{version}");
            Directory.CreateDirectory(runtimesDir);
            SafeZipExtractor.ExtractTarGz(archivePath, runtimesDir);

            // Clean up archive
            try { File.Delete(archivePath); } catch {}

            // Save to settings
            if (!_settingsService.Settings.DownloadedRuntimes.ContainsKey("php"))
            {
                _settingsService.Settings.DownloadedRuntimes["php"] = new System.Collections.Generic.Dictionary<string, string>();
            }
            _settingsService.Settings.DownloadedRuntimes["php"][version] = runtimesDir;
            _settingsService.Save();
        }
    }
}
