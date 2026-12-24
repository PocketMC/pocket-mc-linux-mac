using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using PocketMC.Core.Models;
using PocketMC.Core.Services;

namespace PocketMC.Infrastructure.Services
{
    public class SettingsService : ISettingsService
    {
        private readonly string _configDirectory;
        private Settings _settings;
        private readonly object _fileGate = new();
        private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        public Settings Settings => _settings;

        public SettingsService(string? configDirectory = null)
        {
            if (!string.IsNullOrEmpty(configDirectory))
            {
                _configDirectory = configDirectory;
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                _configDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "PocketMC");
            }
            else
            {
                _configDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "PocketMC");
            }

            Directory.CreateDirectory(_configDirectory);
            _settings = new Settings();
            Load();
        }

        public string GetSettingsDirectory() => _configDirectory;

        public string GetDefaultDataRoot()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "PocketMC");
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pocketmc");
        }

        public string GetDataRoot()
        {
            if (!string.IsNullOrWhiteSpace(_settings.CustomDataRoot))
            {
                return _settings.CustomDataRoot;
            }
            return _configDirectory;
        }

        public void SetDataRoot(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                path = GetDefaultDataRoot();
            }

            _settings.CustomDataRoot = path;
            _settings.HasCompletedInitialSetup = true;
            Save();

            Directory.CreateDirectory(GetInstancesDirectory());
            Directory.CreateDirectory(GetBackupsDirectory());
            Directory.CreateDirectory(GetDownloadsDirectory());
            Directory.CreateDirectory(GetCacheDirectory());
            Directory.CreateDirectory(GetLogsDirectory());
        }

        public string GetInstancesDirectory() => GetOrCreateSubdir("Instances");
        public string GetBackupsDirectory() => GetOrCreateSubdir("Backups");
        public string GetDownloadsDirectory() => GetOrCreateSubdir("Downloads");
        public string GetCacheDirectory() => GetOrCreateSubdir("Cache");
        public string GetLogsDirectory() => GetOrCreateSubdir("Logs");

        private string GetOrCreateSubdir(string name)
        {
            var path = Path.Combine(GetDataRoot(), name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Load()
        {
            var filePath = Path.Combine(_configDirectory, "settings.json");
            lock (_fileGate)
            {
                var file = new FileInfo(filePath);
                if (file.Exists)
                {
                    byte[] contents = File.ReadAllBytes(filePath);
                    if (!OperatingSystem.IsWindows())
                    {
                        const UnixFileMode foreignAccess = UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                            UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                        if ((File.GetUnixFileMode(filePath) & foreignAccess) != 0)
                        {
                            // Do not chmod a target outside PocketMC, or rewrite a linked file in place.
                            if (file.LinkTarget != null)
                                throw new IOException("Secure the linked settings.json to owner-only permissions before opening PocketMC.");
                            WritePrivateSettings(filePath, contents);
                        }
                    }
                    try { _settings = JsonSerializer.Deserialize<Settings>(contents) ?? new Settings(); }
                    catch (JsonException) { _settings = new Settings(); }
                }
                else
                {
                    _settings = new Settings();
                    Save();
                }
            }

            // Ensure directories are created
            Directory.CreateDirectory(GetInstancesDirectory());
            Directory.CreateDirectory(GetBackupsDirectory());
            Directory.CreateDirectory(GetDownloadsDirectory());
            Directory.CreateDirectory(GetCacheDirectory());
            Directory.CreateDirectory(GetLogsDirectory());
        }

        public void Save()
        {
            var filePath = Path.Combine(_configDirectory, "settings.json");
            var options = new JsonSerializerOptions { WriteIndented = true };
            lock (_fileGate)
            {
                if (new FileInfo(filePath).LinkTarget != null)
                    throw new IOException("Saving to a symbolic-link settings.json is not supported. Use a regular file in the PocketMC settings directory.");
                WritePrivateSettings(filePath, JsonSerializer.SerializeToUtf8Bytes(_settings, options));
            }
        }

        internal static void WritePrivateSettings(string path, byte[] contents)
        {
            var temp = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateMode;
                using (var stream = new FileStream(temp, options))
                {
                    stream.Write(contents);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
    }
}
