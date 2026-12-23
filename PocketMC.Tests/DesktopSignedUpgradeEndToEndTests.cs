using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PocketMC.App.ViewModels.Settings;
using PocketMC.Infrastructure.Updates;

namespace PocketMC.Tests;

// Actual package verifier -> embedded production helper -> real ELF promotion and rollback.
// This is ephemeral-key interoperability in a test HOME, not production release authorization.
public class DesktopSignedUpgradeEndToEndTests
{
    private sealed class LinuxUserInstallFactAttribute : FactAttribute
    {
        public LinuxUserInstallFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || Environment.UserName == "root" || DesktopUpdatePackage.CurrentRid == null ||
                !File.Exists("/usr/bin/python3") || !File.Exists("/bin/true") || !File.Exists("/bin/echo"))
                Skip="Requires non-root Linux with system Python 3 and supported CPU.";
        }
    }
    private sealed class LocalRelease(Dictionary<string,byte[]> assets) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
        {
            const string prefix="https://github.com/PocketMC/pocket-mc-linux-mac/releases/download/v1.3.0/";
            string url=req.RequestUri!.AbsoluteUri; Assert.StartsWith(prefix,url);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {Content=new ByteArrayContent(assets[url[prefix.Length..]])});
        }
    }
    [LinuxUserInstallFact]
    public async Task AuthenticatedPackageUsesTheEmbeddedHelperAndPreservesWorldAcrossRollback()
    {
        var root=Directory.CreateTempSubdirectory("pocketmc-update-qa-").FullName;
        try
        {
            var home=Path.Combine(root,"QA home"); var bin=Path.Combine(home,".local","bin");
            var previous=Path.Combine(home,".local","share","pocketmc","releases","build.original");
            Directory.CreateDirectory(bin);Directory.CreateDirectory(previous);
            // Optional local rehearsal: exercise the very same verifier and bundled helper
            // with a candidate release TAR and a previous real PocketMC executable.
            // Supplying one input requires all three; no downloads or publisher keys.
            string? candidateTar=Environment.GetEnvironmentVariable("POCKETMC_QA_LINUX_CANDIDATE_TAR");
            string? candidateExe=Environment.GetEnvironmentVariable("POCKETMC_QA_LINUX_CANDIDATE_EXE");
            string? previousExe=Environment.GetEnvironmentVariable("POCKETMC_QA_LINUX_PREVIOUS_EXE");
            bool full=new[]{candidateTar,candidateExe,previousExe}.Any(v=>!string.IsNullOrWhiteSpace(v));
            if(full) Assert.All(new[]{candidateTar,candidateExe,previousExe},v=>Assert.True(v!=null && Path.IsPathFullyQualified(v) && File.Exists(v),"Provide absolute local paths for the candidate TAR, published executable and previous executable."));
            static string FileHash(string path) { using var stream=File.OpenRead(path);return Convert.ToHexString(SHA256.HashData(stream)); }
            string oldSource=full?previousExe!:"/bin/true", newSource=full?candidateExe!:"/bin/echo";
            var oldExe=Path.Combine(previous,"PocketMC.App");File.Copy(oldSource,oldExe);
            if(OperatingSystem.IsLinux()) File.SetUnixFileMode(oldExe,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            File.WriteAllBytes(Path.Combine(previous,".pocketmc-files"),Encoding.UTF8.GetBytes("./PocketMC.App\0"));
            var launcher=Path.Combine(bin,"pocketmc");File.CreateSymbolicLink(launcher,oldExe);
            var world=Path.Combine(home,".pocketmc","Instances","example","world","level.dat");
            Directory.CreateDirectory(Path.GetDirectoryName(world)!); File.WriteAllText(world,"unchanged world fixture");

            byte[] bytes;
            if(full)
            {
                long length=new FileInfo(candidateTar!).Length;
                Assert.InRange(length,1,256L*1024*1024); // this in-memory test transport is intentionally bounded
                bytes=File.ReadAllBytes(candidateTar!);
            }
            else
            {
                using var packed=new MemoryStream();
                using(var zip=new GZipStream(packed,CompressionMode.Compress,true))
                using(var tar=new TarWriter(zip,leaveOpen:true))
                using(var file=File.OpenRead(newSource))
                    tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile,"PocketMC.App") {
                        DataStream=file,Mode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute
                    });
                bytes=packed.ToArray();
            }
            string rid=DesktopUpdatePackage.CurrentRid!,name=$"PocketMC-{rid}.tar.gz";
            string sha=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var manifest=JsonSerializer.SerializeToUtf8Bytes(new {schema=1,tag="v1.3.0",repository="PocketMC/pocket-mc-linux-mac",assets=new[]{new{rid,name,size=bytes.Length,sha256=sha}}});
            using var signer=ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var sig=signer.SignData(manifest,HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence);
            using var http=new HttpClient(new LocalRelease(new() {
                ["pocketmc-update-v1.json"]=manifest, ["pocketmc-update-v1.json.sig"]=sig,[name]=bytes
            }));
            var packages=new DesktopUpdatePackage(http,signer.ExportSubjectPublicKeyInfoPem(),root,"1.2.0");
            var staged=await packages.StageAsync("v1.3.0",rid); var verified=await packages.VerifyStagedAsync(staged);
            Assert.Equal(sha,verified.Sha256);
            var script=Path.Combine(root,"actual-embedded-helper.sh");
            await using(var resource=typeof(DesktopUpdateControls).Assembly.GetManifestResourceStream("PocketMC.ApplyDesktopUpdate.sh"))
            {
                Assert.NotNull(resource);await using var fs=File.Create(script);await resource!.CopyToAsync(fs);
            }
            async Task RunHelper(params string[] args)
            {
                var psi=new ProcessStartInfo("/bin/bash") {UseShellExecute=false,RedirectStandardError=true,RedirectStandardOutput=true};
                psi.Environment["HOME"]=home;psi.Environment["PATH"]="/usr/bin:/bin";
                foreach(var key in new[]{"BASH_ENV","ENV","PYTHONPATH","PYTHONHOME"})psi.Environment.Remove(key);
                psi.ArgumentList.Add(script); foreach(var a in args)psi.ArgumentList.Add(a);
                using var p=Process.Start(psi)!;
                var err=p.StandardError.ReadToEndAsync();var output=p.StandardOutput.ReadToEndAsync();
                await Task.WhenAll(err,output,p.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(full?180:20));
                Assert.True(p.ExitCode==0,await err);
            }
            await RunHelper("apply",verified.Path,verified.Sha256,staged.Tag,oldExe);
            var active=new FileInfo(launcher).LinkTarget;Assert.NotNull(active);Assert.NotEqual(oldExe,active);
            Assert.Equal(FileHash(newSource),FileHash(active!));Assert.Equal("unchanged world fixture",File.ReadAllText(world));
            await RunHelper("rollback",active!);
            Assert.Equal(oldExe,new FileInfo(launcher).LinkTarget);
            Assert.Equal(FileHash(oldSource),FileHash(oldExe));
            Assert.Equal("unchanged world fixture",File.ReadAllText(world));
        }
        finally {Directory.Delete(root,true);}
    }
}
