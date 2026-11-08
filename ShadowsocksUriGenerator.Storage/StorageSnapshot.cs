using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Storage;

public sealed class StorageSnapshot(long revision, Users users, Nodes nodes, Settings settings) : IDisposable
{
    public long Revision { get; } = revision;
    public Users Users { get; } = users;
    public Nodes Nodes { get; } = nodes;
    public Settings Settings { get; } = settings;

    public void Dispose() => Nodes.Dispose();
}
