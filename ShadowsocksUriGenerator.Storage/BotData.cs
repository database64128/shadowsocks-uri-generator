namespace ShadowsocksUriGenerator.Storage;

public sealed class BotData
{
    public string BotToken { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public bool UsersCanSeeAllUsers { get; set; }
    public bool UsersCanSeeAllGroups { get; set; }
    public bool UsersCanSeeGroupDataUsage { get; set; }
    public bool UsersCanSeeGroupDataLimit { get; set; }
    public bool AllowChatAssociation { get; set; } = true;
    public Dictionary<long, string> ChatAssociations { get; set; } = [];
}
