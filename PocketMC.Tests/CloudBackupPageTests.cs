using PocketMC.Core.Models;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;

public class CloudBackupPageTests
{
    [Fact]
    public async Task SubsequentPagesAreIncludedOnceAndNonArchivesAreNotPresentedAsWorldBackups()
    {
        var cursors=new List<string?>();
        var result=await CloudBackupPages.LoadAsync((cursor,ct)=>{
            cursors.Add(cursor);
            var ids=cursor==null?new[]{"a.zip","notes.txt"}:new[]{"a.zip","b.ZIP"};
            return Task.FromResult((ids.Select(i=>new CloudRemoteBackupItem{ProviderFileId=i,FileName=i}).ToList(),cursor==null?"page-2":null));
        },default);
        Assert.Equal(new string?[]{null,"page-2"},cursors);
        Assert.Equal(new[]{"a.zip","b.ZIP"},result.Select(item=>item.FileName));
    }

    [Fact]
    public async Task RepeatedContinuationDoesNotPresentPartialListForRetention()
    {
        await Assert.ThrowsAsync<IOException>(()=>CloudBackupPages.LoadAsync((cursor,ct)=>
            Task.FromResult((new List<CloudRemoteBackupItem>(),(string?)"same")),default));
    }

    [Fact]
    public void OneDriveContinuationMustRemainInsideTheDocumentedGraphListingService()
    {
        Assert.Equal("graph.microsoft.com",CloudBackupPages.GraphPageUri("https://graph.microsoft.com/v1.0/drives/d/items/i/children?$skiptoken=next").Host);
        Assert.Throws<IOException>(()=>CloudBackupPages.GraphPageUri("https://other.invalid/v1.0/drives/d/items/i/children"));
    }
}
