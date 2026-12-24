using PocketMC.Infrastructure.Updates;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
namespace PocketMC.Tests;

public sealed class DesktopUpdateTrustTests
{
    // Dummy package bytes and ephemeral keys only. No account, publisher key or network.
    private sealed class Fixture : HttpMessageHandler
    {
        internal readonly Dictionary<string,byte[]> Files=new(); internal int Requests;
        internal readonly byte[] Package="PocketMC test artifact"u8.ToArray();
        internal const string Name="PocketMC-linux-x64.tar.gz", Tag="v1.2.0", Manifest="pocketmc-update-v1.json";
        internal void Seed(ECDsa key,string repo="PocketMC/pocket-mc-linux-mac",string tag=Tag)
        {
            var assets=new[]{new{rid="linux-x64",name=Name,sha256=Convert.ToHexString(SHA256.HashData(Package)),size=Package.Length}};
            var raw=JsonSerializer.SerializeToUtf8Bytes(new{schema=1,repository=repo,tag,assets});
            Files[Manifest]=raw;Files[Manifest+".sig"]=key.SignData(raw,HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence);
            Files[Name]=Package;
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            Requests++;Assert.Equal("github.com",req.RequestUri!.Host);
            Assert.StartsWith("/PocketMC/pocket-mc-linux-mac/releases/download/"+Tag+"/",req.RequestUri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(Files[req.RequestUri.Segments.Last()])});
        }
    }
    [Theory]
    [InlineData("ok")][InlineData("missing-key")][InlineData("wrong-key")][InlineData("wrong-repo")]
    [InlineData("wrong-tag")][InlineData("wrong-rid")][InlineData("truncated")][InlineData("same-size-corrupt")]
    [InlineData("oversized-manifest")][InlineData("downgrade")]
    public async Task OnlyNewerExactSignedPackageCanBeStagedAndReverified(string scenario)
    {
        var temp=Directory.CreateTempSubdirectory("pocketmc-publictrust-");
        try
        {
            using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var unrelated=ECDsa.Create(ECCurve.NamedCurves.nistP256);
            using var stub=new Fixture(); using var http=new HttpClient(stub);
            stub.Seed(key,scenario=="wrong-repo"?"test/elsewhere":"PocketMC/pocket-mc-linux-mac",scenario=="wrong-tag"?"v1.2.1":Fixture.Tag);
            var publicKey=scenario=="missing-key"?null:(scenario=="wrong-key"?unrelated:key).ExportSubjectPublicKeyInfoPem();
            var updates=new DesktopUpdatePackage(http,publicKey,temp.FullName,scenario=="downgrade"?"2.0":"1.1");
            if(scenario=="truncated")stub.Files[Fixture.Name]=stub.Package[..^1];
            if(scenario=="same-size-corrupt")stub.Files[Fixture.Name]=new byte[stub.Package.Length];
            if(scenario=="oversized-manifest")stub.Files[Fixture.Manifest]=new byte[65537];
            var attempt=()=>updates.StageAsync(Fixture.Tag,scenario=="wrong-rid"?"osx-x64":"linux-x64");
            if(scenario!="ok")
            {
                Assert.NotNull(await Record.ExceptionAsync(attempt));
                if(scenario is "missing-key" or "downgrade")Assert.Equal(0,stub.Requests);
                Assert.Empty(Directory.EnumerateDirectories(temp.FullName,"candidate-*",SearchOption.AllDirectories));
                return;
            }
            var staged=await attempt();
            var (path,hash)=await updates.VerifyStagedAsync(staged);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(stub.Package)).ToLowerInvariant(),hash);
            await File.WriteAllBytesAsync(path,new byte[stub.Package.Length]);
            await Assert.ThrowsAsync<InvalidDataException>(()=>updates.VerifyStagedAsync(staged));
            updates.Discard(staged);Assert.False(Directory.Exists(staged.Directory));
        }
        finally{temp.Delete(true);}
    }
}
