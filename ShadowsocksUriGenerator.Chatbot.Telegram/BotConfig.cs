namespace ShadowsocksUriGenerator.Chatbot.Telegram;

public sealed class BotConfig
{
    public const string SectionName = "TelegramBot";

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
    /// Defaults to false.
    /// </summary>
    public bool UsersCanSeeGroupDataLimit { get; set; }

    /// <summary>
    /// Gets or sets whether users may create or remove a Telegram association.
    /// Linking requires a one-time registration or bot-link token.
    /// Defaults to true.
    /// </summary>
    public bool AllowChatAssociation { get; set; } = true;
}
