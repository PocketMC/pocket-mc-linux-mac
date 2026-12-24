using System.Security;
using System.Text;
using System.Xml.Linq;
namespace PocketMC.Platform.Lifecycle;

/// <summary>Per-user only. No sudo, shell, launchctl bootstrap, or system-wide ownership.</summary>
public sealed class DesktopLoginItem(bool mac, string home, string? configHome, string? executable)
{
    public const string Marker = "PocketMC managed login item v1";
    public string EntryPath => mac
        ? Path.Combine(home,"Library","LaunchAgents","io.github.pocketmc.desktop.plist")
        : Path.Combine(string.IsNullOrEmpty(configHome) || !Path.IsPathRooted(configHome) ? Path.Combine(home,".config") : configHome,
                       "autostart","io.github.pocketmc.desktop");
    public bool Available => !string.IsNullOrWhiteSpace(executable) && Path.IsPathFullyQualified(executable)
        && executable.IndexOfAny(['\r','\n','\0']) < 0
        && (!mac || !executable.StartsWith("/Volumes/",StringComparison.Ordinal) && !executable.Contains("/AppTranslocation/",StringComparison.Ordinal));
    public static DesktopLoginItem ForCurrentProcess()
    {
        string home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var exe=Environment.ProcessPath; var mac=OperatingSystem.IsMacOS();
        if (!(mac || OperatingSystem.IsLinux()) || !string.Equals(Path.GetFileName(exe),"PocketMC.App",StringComparison.OrdinalIgnoreCase)) exe=null;
        if (exe != null && OperatingSystem.IsLinux())
        {
            // The TAR installer has versioned payloads. Reference its stable launcher,
            // but only when that symlink actually resolves to this exact installation.
            foreach (var file in new[]{Path.Combine(home,".local","bin","pocketmc"),"/usr/local/bin/pocketmc","/usr/bin/pocketmc"})
            {
                try { if (File.ResolveLinkTarget(file,true)?.FullName == exe) { exe=file; break; } }
                catch (Exception e) when(e is IOException or UnauthorizedAccessException) { }
            }
        }
        return new(mac,home,Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),exe);
    }
    public bool IsEnabled()
    {
        var file=new FileInfo(EntryPath);
        if (file.LinkTarget != null || !file.Exists || file.Length > 32768) return false;
        return File.ReadAllText(EntryPath).Contains(Marker,StringComparison.Ordinal);
    }
    public void SetEnabled(bool enabled)
    {
        if (!Available) throw new InvalidOperationException("Install and launch PocketMC normally before setting up login.");
        var file=new FileInfo(EntryPath);
        if (file.LinkTarget != null || (file.Exists && !IsEnabled()))
            throw new IOException("A different login item already uses this name. No file was changed.");
        if (!enabled) { if(file.Exists) file.Delete(); return; }
        if (file.Exists) return;
        string parent=file.DirectoryName!; Directory.CreateDirectory(parent);
        string stage=Path.Combine(parent,".pocketmc-login-"+Guid.NewGuid().ToString("N"));
        try {
            File.WriteAllText(stage,mac ? Plist(executable!) : DesktopEntry(executable!),new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(stage,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            File.Move(stage,EntryPath,overwrite:false);
        } finally { File.Delete(stage); }
    }
    private static string DesktopEntry(string path)
    {
        // Freedesktop desktop-entry string escapes are processed before Exec
        // quoting. Percent is a field code unless doubled. Never run a shell.
        string quoted=path.Replace("\\","\\\\").Replace("\"","\\\"").Replace("$","\\$").Replace("`","\\`").Replace("%","%%").Replace("\\","\\\\");
        return $"[Desktop Entry]\n# {Marker}\nType=Application\nName=PocketMC\nExec=\"{quoted}\"\nTerminal=false\n";
    }
    private static string Plist(string path)
    {
        var xml=new XDocument(new XDeclaration("1.0","UTF-8",null),new XComment(Marker),
            new XElement("plist",new XAttribute("version","1.0"),new XElement("dict",
                new XElement("key","Label"),new XElement("string","io.github.pocketmc.desktop"),
                new XElement("key","ProgramArguments"),new XElement("array",new XElement("string",path)),
                new XElement("key","RunAtLoad"),new XElement("true"))));
        return xml.ToString();
    }
}
