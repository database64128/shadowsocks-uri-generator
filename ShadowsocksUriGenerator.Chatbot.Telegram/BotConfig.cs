using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Chatbot.Telegram;

public sealed class BotConfig
{
    public static BotConfig FromDatabase(BotData? data) => FromDatabase(data, null);

    public static BotConfig FromRecord(BotSettingsRecord? record) => record is null
        ? new()
        : new()
        {
            BotToken = record.BotToken,
            ServiceName = record.ServiceName,
            UsersCanSeeAllUsers = record.UsersCanSeeAllUsers,
            UsersCanSeeAllGroups = record.UsersCanSeeAllGroups,
            UsersCanSeeGroupDataUsage = record.UsersCanSeeGroupDataUsage,
            UsersCanSeeGroupDataLimit = record.UsersCanSeeGroupDataLimit,
            AllowChatAssociation = record.AllowChatAssociation,
        };

    public static BotConfig FromDatabase(BotData? data, Users? users)
    {
        if (data is null)
            return new();

        var secrets = users?.UserDict.Values
            .GroupBy(user => user.Id)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().DeliverySecret);
        return new()
        {
            BotToken = data.BotToken,
            ServiceName = data.ServiceName,
            UsersCanSeeAllUsers = data.UsersCanSeeAllUsers,
            UsersCanSeeAllGroups = data.UsersCanSeeAllGroups,
            UsersCanSeeGroupDataUsage = data.UsersCanSeeGroupDataUsage,
            UsersCanSeeGroupDataLimit = data.UsersCanSeeGroupDataLimit,
            AllowChatAssociation = data.AllowChatAssociation,
            ChatAssociations = secrets is null ? [] : data.ChatAssociations
                .Where(association => secrets.ContainsKey(association.Value))
                .ToDictionary(association => association.Key, association => secrets[association.Value]),
        };
    }

    public void UpdateDatabase(BotData data)
    {
        data.BotToken = BotToken;
        data.ServiceName = ServiceName;
        data.UsersCanSeeAllUsers = UsersCanSeeAllUsers;
        data.UsersCanSeeAllGroups = UsersCanSeeAllGroups;
        data.UsersCanSeeGroupDataUsage = UsersCanSeeGroupDataUsage;
        data.UsersCanSeeGroupDataLimit = UsersCanSeeGroupDataLimit;
        data.AllowChatAssociation = AllowChatAssociation;
    }

    /// Gets the default bot config version
    /// used by this version of the app.
    /// </summary>
    public static int DefaultVersion => 1;

    /// <summary>
    /// Gets or sets the bot config version number.
    /// </summary>
    public int Version { get; set; } = DefaultVersion;

    /// <summary>
    /// Gets or sets the Telegram bot token.
    /// </summary>
    public string BotToken { get; set; } = "";

    /// <summary>
    /// Gets or sets the name of the service.
    /// The service name will be displayed in the welcome message.
    /// </summary>
    public string ServiceName { get; set; } = "";

    /// <summary>
    /// Gets or sets whether to allow any user to
    /// see all registered users.
    /// Defaults to false.
    /// </summary>
    public bool UsersCanSeeAllUsers { get; set; }

    /// <summary>
    /// Gets or sets whether to allow any user to
    /// see all server groups.
    /// Defaults to false.
    /// Users can only see groups they are in.
    /// Change to true to allow everyone to see every group.
    /// </summary>
    public bool UsersCanSeeAllGroups { get; set; }

    /// <summary>
    /// Gets or sets whether users are allowed
    /// to query group data usage metrics.
    /// Defaults to false.
    /// </summary>
    public bool UsersCanSeeGroupDataUsage { get; set; }

    /// <summary>
    /// Gets or sets whether users are allowed
    /// to see other group member's data limit.
    /// Defaults to false;
    /// </summary>
    public bool UsersCanSeeGroupDataLimit { get; set; }

    /// <summary>
    /// Gets or sets whether users may create or remove a Telegram association.
    /// Linking requires a one-time registration or bot-link token.
    /// Defaults to true.
    /// </summary>
    public bool AllowChatAssociation { get; set; } = true;

    /// <summary>
    /// Gets or sets the dictionary to store chat association data.
    /// Key is Telegram user ID. Values are legacy delivery secrets; the database stores numeric user IDs.
    /// </summary>
    public Dictionary<long, string> ChatAssociations { get; set; } = [];

    /// <summary>
    /// Updates the current object to the latest version.
    /// </summary>
    public void UpdateBotConfig()
    {
        switch (Version)
        {
            case 0: // nothing to do
                Version++;
                goto default; // go to the next update path
            default:
                break;
        }
    }
}
