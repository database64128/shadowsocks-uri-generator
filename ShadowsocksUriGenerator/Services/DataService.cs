using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Services;

/// <summary>
/// Holds the snapshot objects a bot command needs. Persistence lives in the storage layer.
/// </summary>
public sealed class DataService(Users users, Nodes nodes, Settings settings)
{
    public Users UsersData { get; } = users;

    public Nodes NodesData { get; } = nodes;

    public Settings SettingsData { get; } = settings;
}
