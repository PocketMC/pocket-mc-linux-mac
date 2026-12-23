using Microsoft.Identity.Client;
using PocketMC.Infrastructure.Services;

namespace PocketMC.Tests;

public class CloudBackupAccountSelectionTests
{
    private sealed class FixtureAccount(string id) : IAccount
    {
        public string Username => id + "@fixture.invalid";
        public string Environment => "fixture.invalid";
        public AccountId HomeAccountId { get; } = new(id, "id-" + id, "tenant-" + id);
    }

    [Fact]
    public void OneDriveUsesConnectedHomeAccountNeverFirstInCache()
    {
        IAccount first = new FixtureAccount("account-a");
        IAccount selected = new FixtureAccount("account-b");
        Assert.Same(selected, OneDriveBackupProvider.SelectConnectedAccount(new[] { first, selected }, "account-b"));
        Assert.Null(OneDriveBackupProvider.SelectConnectedAccount(new[] { first }, "account-b"));
        Assert.Null(OneDriveBackupProvider.SelectConnectedAccount(new[] { first }, ""));
        Assert.Null(OneDriveBackupProvider.SelectConnectedAccount(Array.Empty<IAccount>(), "account-b"));
    }
}
