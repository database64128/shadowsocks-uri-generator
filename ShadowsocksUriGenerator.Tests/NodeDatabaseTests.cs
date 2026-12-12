using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class NodeDatabaseTests
{
    [Test]
    public async Task EditRejectsPortsOutsideTcpUdpRange()
    {
        string directory = Path.Combine(Environment.CurrentDirectory, $"node-database-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var store = await ApplicationDatabase.OpenAsync(directory);
        try
        {
            await store.WriteAsync(db =>
            {
                db.Groups.Add(new GroupRecord { Name = "group", IsPublic = true });
                return Task.CompletedTask;
            });
            var nodes = new NodeDatabase(store.Options);
            await Assert.That((await nodes.AddAsync("group", "node", "example.com", 8388,
                null, null, null, null, null, [], [])).Status).IsEqualTo(NodeMutationStatus.Success);

            foreach (int port in new[] { -1, 65536 })
            {
                await Assert.That((await nodes.EditAsync("group", "node", null, port,
                    null, null, null, null, false, null, false, false, [], [], [], false)).Status)
                    .IsEqualTo(NodeMutationStatus.InvalidInput);
            }

            var node = await store.FindNodeAsync("group", "node");
            await Assert.That(node!.Port).IsEqualTo(8388);
        }
        finally
        {
            store.Dispose();
            TestDirectory.Delete(directory, recursive: true);
        }
    }
}
