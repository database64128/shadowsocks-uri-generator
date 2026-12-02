using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Storage;

public sealed class StorageSnapshot(long revision, Users users, Nodes nodes, Settings settings, BotData? bot = null) : IDisposable
{
    public long Revision { get; } = revision;
    public Users Users { get; } = users;
    public Nodes Nodes { get; } = nodes;
    public Settings Settings { get; } = settings;
    public BotData? Bot { get; set; } = bot;
    public IReadOnlyDictionary<long, string> ApprovedTelegramAssociations { get; init; } = new Dictionary<long, string>();

    public void Dispose() => Nodes.Dispose();
}
