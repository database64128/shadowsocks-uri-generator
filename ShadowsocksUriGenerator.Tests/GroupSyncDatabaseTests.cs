using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class GroupSyncDatabaseTests
{
    [Test]
    public async Task RemovingOutlineServerResetsUsageAndCredentials()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-outline-remove-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.WriteAsync(async db =>
            {
                db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "alice", BytesUsed = 80 });
                db.Groups.Add(new GroupRecord
                {
                    Name = "alpha",
                    IsPublic = true,
                    OwnerUserId = 1,
                    OutlineApiUrl = "https://outline.example/secret",
                    OutlineCertSha256 = new string('a', 64),
                    HasOutlineServerInfo = true,
                    BytesUsed = 80,
                });
                db.Memberships.Add(new MembershipRecord
                {
                    UserName = "alice",
                    GroupName = "alpha",
                    Method = "aes-256-gcm",
                    Password = "password",
                    BytesUsed = 80,
                    BytesRemaining = 20,
                    DataLimitInBytes = 100,
                });
                await db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.NextUserId, 2));
            });

            var removed = await new GroupSyncDatabase(store.Options).RemoveOutlineServerAsync("alpha", removeCredentials: true);

            await Assert.That(removed).IsTrue();
            var group = await store.FindGroupAsync("alpha");
            await Assert.That(group!.OutlineApiUrl).IsNull();
            await Assert.That(group.HasOutlineServerInfo).IsFalse();
            await Assert.That(group.BytesUsed).IsEqualTo(0UL);
            var membership = await store.FindMembershipAsync("alice", "alpha");
            await Assert.That(membership!.BytesUsed).IsEqualTo(0UL);
            await Assert.That(membership.BytesRemaining).IsEqualTo(100UL);
            await Assert.That(membership.Method).IsEqualTo("");
            await Assert.That(membership.Password).IsEqualTo("");
            var user = await store.FindUserAsync("alice");
            await Assert.That(user!.BytesUsed).IsEqualTo(0UL);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
