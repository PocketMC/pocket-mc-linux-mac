using PocketMC.Platform.Appearance;
using PocketMC.App.Services;
using Xunit;

namespace PocketMC.Tests;

public sealed class DesktopWallpaperTests : IDisposable
{
    private readonly DirectoryInfo _tmp = Directory.CreateTempSubdirectory("pocketmc-wallpaper-");
    private string NewImage(string name)
    {
        var path = Path.Combine(_tmp.FullName, name);
        File.WriteAllBytes(path, new byte[] {1, 2});
        return path;
    }

    [Theory]
    [InlineData("https://example.test/photo.png")]
    [InlineData("file://another-host/share/photo.png")]
    [InlineData("relative/path.jpg")]
    [InlineData("file:///not-a-real-pocketmc-file")]
    public void DoesNotOpenRemoteOrMissingFiles(string path) => Assert.Null(DesktopWallpaper.LocalFile(path));

    [Fact]
    public async Task GnomeDarkFallbackReadsLocalUriAndKeepsSpaces()
    {
        var file = NewImage("wall paper.png"); var keys = new List<string>();
        var reader = new DesktopWallpaper((exe, args, ct) => {
            Assert.Equal("/usr/bin/gsettings", exe);
            keys.Add(args[^1]); return Task.FromResult<string?>(args[^1] == "picture-uri-dark" ? "''" : $"'{new Uri(file).AbsoluteUri}'");
        });
        Assert.Equal(file, await reader.DiscoverAsync("linux", "ubuntu:GNOME", _tmp.FullName, true, default));
        Assert.Equal(new[] { "picture-uri-dark", "picture-uri" }, keys);
    }

    [Fact]
    public async Task KdeUsesOnlyTheRegisteredWallpaperPluginImageNotOtherConfigPaths()
    {
        var file = NewImage("desk.jpg"); var other = NewImage("wrong.jpg");
        await File.WriteAllTextAsync(Path.Combine(_tmp.FullName, "plasma-org.kde.plasma.desktop-appletsrc"),
            $"[Other]\nImage={other}\n[Containments][17][Wallpaper][org.kde.image][General]\nImage={file}\n");
        var reader = new DesktopWallpaper((_, _, _) => throw new InvalidOperationException("Unexpected executable"));
        Assert.Equal(file, await reader.DiscoverAsync("linux", "KDE", _tmp.FullName, false, default));
    }

    [Fact]
    public async Task XfceQueriesOnlyNamedWallpaperProperties()
    {
        var found = NewImage("desk.jpg"); int queries = 0;
        var reader = new DesktopWallpaper((exe, args, ct) => {
            Assert.Equal("/usr/bin/xfconf-query", exe);
            queries++;
            if (args.Contains("-l")) return Task.FromResult<string?>("/background/some-other-setting\n/backdrop/screen0/monitor0/workspace0/last-image");
            Assert.Equal("/backdrop/screen0/monitor0/workspace0/last-image", args[^1]);
            return Task.FromResult<string?>(found);
        });
        Assert.Equal(found, await reader.DiscoverAsync("linux", "XFCE", _tmp.FullName, false, default));
        Assert.Equal(2, queries);
    }

    [Fact]
    public async Task MacQueryUsesOnlyAppKitAndUnsupportedDesktopsNeedNoCommand()
    {
        var found = NewImage("desk.jpg"); int calls = 0;
        var reader = new DesktopWallpaper((exe, args, ct) => {
            Assert.Equal("/usr/bin/osascript", exe);
            Assert.Contains("desktopImageURLForScreen", args[^1]); Assert.DoesNotContain("System Events", args[^1]);
            calls++; return Task.FromResult<string?>(found);
        });
        Assert.Equal(found, await reader.DiscoverAsync("mac", "", _tmp.FullName, false, default));
        Assert.Null(await reader.DiscoverAsync("linux", "unknown", _tmp.FullName, false, default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void SamePathReplacedAndChangingBlurInvalidateCacheButTintDoesNot()
    {
        var found = NewImage("wall.jpg"); var key = WallpaperBackdropService.WallpaperKey(found, 25);
        Assert.Equal(key, WallpaperBackdropService.WallpaperKey(found, 25));
        Assert.NotEqual(key, WallpaperBackdropService.WallpaperKey(found, 50));
        File.WriteAllBytes(found, new byte[] {8, 7, 9, 1});
        Assert.NotEqual(key, WallpaperBackdropService.WallpaperKey(found, 25));
    }

    public void Dispose() => _tmp.Delete(recursive:true);
}
