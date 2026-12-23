using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PocketMC.Infrastructure.Updates;

public sealed record StagedDesktopUpdate(string Directory,string Tag,string Rid);
internal sealed record VerifiedAsset(string Name,long Size,string Digest);

/// <summary>Verify a release manifest against the public key embedded in this installed build,
/// then verify the exact package bytes. No credentials, untrusted shell commands or release-provided keys.</summary>
public sealed class DesktopUpdatePackage(HttpClient http,string? publicKey,string configRoot,string installed)
{
    public static string? CurrentRid => RuntimeInformation.ProcessArchitecture switch {
        Architecture.X64 when OperatingSystem.IsLinux()=>"linux-x64", Architecture.Arm64 when OperatingSystem.IsLinux()=>"linux-arm64",
        Architecture.X64 when OperatingSystem.IsMacOS()=>"osx-x64", Architecture.Arm64 when OperatingSystem.IsMacOS()=>"osx-arm64", _=>null
    };
    public static string? ReadEmbeddedPublicKey()
    {
        using var stream=typeof(DesktopUpdatePackage).Assembly.GetManifestResourceStream("PocketMC.UpdatePublisher.pem");
        if(stream==null) return null;
        using var reader=new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }
    public bool HasPublisherKey=>publicKey?.TrimStart().StartsWith("-----BEGIN PUBLIC KEY-----",StringComparison.Ordinal)==true;
    private const string ReleaseRoot="https://github.com/PocketMC/pocket-mc-linux-mac/releases/download/";
    private const long MaxPackageSize=1024L*1024*1024;
    private const string ManifestName="pocketmc-update-v1.json";
    private static string ExpectedName(string rid)=>rid switch {
        "linux-x64" or "linux-arm64" => $"PocketMC-{rid}.tar.gz",
        "osx-x64" or "osx-arm64" => $"PocketMC-{rid}.dmg",
        _=>throw new PlatformNotSupportedException("This OS or CPU does not have a native update package.")
    };
    private string Root=>Path.Combine(Path.GetFullPath(configRoot),"desktop-updates");
    private static void EnsurePrivate(string dir)
    {
        if(OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else Directory.CreateDirectory(dir,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        if(new DirectoryInfo(dir).LinkTarget!=null)throw new IOException("Refusing a linked update directory.");
        if(!OperatingSystem.IsWindows() && ((int)File.GetUnixFileMode(dir)&63)!=0)throw new IOException("Update directory must be private to this account.");
    }
    private void RequireNewTag(string tag)
    {
        if(!Regex.IsMatch(tag,@"^v?[0-9][0-9A-Za-z.+-]{0,127}$",RegexOptions.CultureInvariant) ||
           !Services.UpdateService.IsNewerRelease(tag,installed))throw new InvalidDataException("Update is not newer than this installed version.");
    }
    private VerifiedAsset Verify(byte[] bytes,byte[] signature,string tag,string rid)
    {
        if(!HasPublisherKey)throw new InvalidOperationException("This build does not contain a publisher update key. Use the official Releases page.");
        using var ec=ECDsa.Create(); ec.ImportFromPem(publicKey!);
        if(ec.KeySize!=256 || !ec.VerifyData(bytes,signature,HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence))
            throw new InvalidDataException("The update manifest did not pass publisher verification.");
        using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
        var root=doc.RootElement;
        if(root.GetProperty("schema").GetInt32()!=1 || root.GetProperty("tag").GetString()!=tag ||
           root.GetProperty("repository").GetString()!="PocketMC/pocket-mc-linux-mac")
            throw new InvalidDataException("Manifest does not describe the requested PocketMC release.");
        var entries=root.GetProperty("assets").EnumerateArray().Where(a=>a.GetProperty("rid").GetString()==rid).ToArray();
        if(entries.Length!=1)throw new InvalidDataException("No unique package for this system in signed manifest.");
        var entry=entries[0]; string name=entry.GetProperty("name").GetString() ?? "";
        string digest=entry.GetProperty("sha256").GetString() ?? ""; long size=entry.GetProperty("size").GetInt64();
        if(name!=ExpectedName(rid) || size<=0 || size>MaxPackageSize || !Regex.IsMatch(digest,"^[0-9a-fA-F]{64}$"))
            throw new InvalidDataException("Invalid package name, size or checksum in signed manifest.");
        return new(name,size,digest.ToLowerInvariant());
    }
    private async Task<HttpResponseMessage> GetAsync(string url,CancellationToken token)
    {
        using var req=new HttpRequestMessage(HttpMethod.Get,url); req.Headers.UserAgent.Add(new ProductInfoHeaderValue("PocketMC-DesktopUpdater","1"));
        var response=await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        try{response.EnsureSuccessStatusCode();return response;}catch{response.Dispose();throw;}
    }
    private async Task<byte[]> ReadBoundedAsync(string url,int limit,CancellationToken token)
    {
        using var res=await GetAsync(url,token).ConfigureAwait(false);
        await using var ins=await res.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await BoundedAsync(ins,limit,token).ConfigureAwait(false);
    }
    private static async Task<byte[]> BoundedAsync(Stream input,int limit,CancellationToken token)
    {
        using var data=new MemoryStream(); var buf=new byte[4096]; int n;
        while((n=await input.ReadAsync(buf,token).ConfigureAwait(false))!=0)
        { if(data.Length+n>limit)throw new InvalidDataException("Update metadata exceeded size limit."); await data.WriteAsync(buf.AsMemory(0,n),token); }
        return data.ToArray();
    }
    private static async Task VerifyStreamAsync(Stream input,Stream? destination,VerifiedAsset asset,IProgress<double>? progress,CancellationToken token)
    {
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf=new byte[128*1024]; long total=0; double lastPercent=-1; int n;
        while((n=await input.ReadAsync(buf,token).ConfigureAwait(false))!=0)
        {
            total+=n; if(total>asset.Size)throw new InvalidDataException("Update larger than the signed size.");
            sha.AppendData(buf,0,n); if(destination!=null)await destination.WriteAsync(buf.AsMemory(0,n),token).ConfigureAwait(false);
            double percent=100d*total/asset.Size;
            if(percent>=lastPercent+0.5 || total==asset.Size){progress?.Report(percent);lastPercent=percent;}
        }
        if(total!=asset.Size || !CryptographicOperations.FixedTimeEquals(sha.GetHashAndReset(),Convert.FromHexString(asset.Digest)))
            throw new InvalidDataException("Update package did not match its signed size and checksum.");
    }
    public async Task<StagedDesktopUpdate> StageAsync(string tag,string rid,IProgress<double>? progress=null,CancellationToken token=default)
    {
        RequireNewTag(tag); _=ExpectedName(rid);
        if(!HasPublisherKey)throw new InvalidOperationException("No publisher update key is configured in this build.");
        string release=ReleaseRoot+Uri.EscapeDataString(tag)+"/";
        byte[] manifest=await ReadBoundedAsync(release+ManifestName,65536,token), sig=await ReadBoundedAsync(release+ManifestName+".sig",256,token);
        var asset=Verify(manifest,sig,tag,rid);
        EnsurePrivate(Root);
        string dir=Path.Combine(Root,"candidate-"+Guid.NewGuid().ToString("N"));
        EnsurePrivate(dir);
        try
        {
            using var res=await GetAsync(release+asset.Name,token).ConfigureAwait(false);
            if(res.Content.Headers.ContentLength is long len && len!=asset.Size)throw new InvalidDataException("Unexpected update size.");
            await using(var ins=await res.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            await using(var dest=new FileStream(Path.Combine(dir,asset.Name),FileMode.CreateNew,FileAccess.Write,FileShare.None))
               await VerifyStreamAsync(ins,dest,asset,progress,token).ConfigureAwait(false);
            await File.WriteAllBytesAsync(Path.Combine(dir,ManifestName),manifest,token);
            await File.WriteAllBytesAsync(Path.Combine(dir,ManifestName+".sig"),sig,token);
            return new(dir,tag,rid);
        }
        catch{ Directory.Delete(dir,true);throw; }
    }
    public void Discard(StagedDesktopUpdate staged)
    {
        string candidate=Path.GetFullPath(staged.Directory);
        if(Path.GetDirectoryName(candidate)==Root && Regex.IsMatch(Path.GetFileName(candidate),"^candidate-[a-f0-9]{32}$") &&
           Directory.Exists(candidate) && new DirectoryInfo(candidate).LinkTarget==null)
            Directory.Delete(candidate,true);
    }
    public async Task<(string Path,string Sha256)> VerifyStagedAsync(StagedDesktopUpdate update,CancellationToken token=default)
    {
        RequireNewTag(update.Tag);
        string dir=Path.GetFullPath(update.Directory);
        if(Path.GetDirectoryName(dir)!=Root || !Regex.IsMatch(Path.GetFileName(dir),"^candidate-[a-f0-9]{32}$") || !Directory.Exists(dir))
            throw new InvalidDataException("Unrecognized update staging directory.");
        EnsurePrivate(dir);
        async Task<byte[]> ReadMetadata(string filename,int bound)
        {
            var info=new FileInfo(Path.Combine(dir,filename)); if(info.LinkTarget!=null)throw new IOException("Linked metadata is not supported.");
            await using var fs=info.OpenRead(); return await BoundedAsync(fs,bound,token).ConfigureAwait(false);
        }
        var asset=Verify(await ReadMetadata(ManifestName,65536),await ReadMetadata(ManifestName+".sig",256),update.Tag,update.Rid);
        var path=Path.Combine(dir,asset.Name);
        if(new FileInfo(path).LinkTarget!=null)throw new IOException("Linked update package is not supported.");
        await using var ins=File.OpenRead(path);await VerifyStreamAsync(ins,null,asset,null,token).ConfigureAwait(false);
        return(path,asset.Digest);
    }
}
