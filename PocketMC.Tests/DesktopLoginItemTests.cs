using System.Xml.Linq;
using PocketMC.Platform.Lifecycle;
namespace PocketMC.Tests;
public sealed class DesktopLoginItemTests
{
    [Theory][InlineData(false)][InlineData(true)] public void LoginIsOptInAtomicAndNeverDeletesUnownedEntry(bool mac)
    {
        string root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var exe=Path.Combine(root,"Apps & packs 100%", "PocketMC.App");
            var item=new DesktopLoginItem(mac,root,Path.Combine(root,"custom config"),exe);
            Assert.False(item.IsEnabled()); item.SetEnabled(true); Assert.True(item.IsEnabled());
            if(mac) Assert.Contains(XDocument.Load(item.EntryPath).Descendants("string"),s=>s.Value==exe);
            else Assert.Contains("100%%",File.ReadAllText(item.EntryPath));
            item.SetEnabled(true); item.SetEnabled(false); Assert.False(File.Exists(item.EntryPath));
            File.WriteAllText(item.EntryPath,"not PocketMC");
            Assert.Throws<IOException>(()=>item.SetEnabled(true));
            Assert.Throws<IOException>(()=>item.SetEnabled(false));
            Assert.Equal("not PocketMC",File.ReadAllText(item.EntryPath));
        } finally { Directory.Delete(root,true); }
    }
}
