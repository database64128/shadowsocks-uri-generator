using ShadowsocksUriGenerator.Chatbot.Telegram.Storage;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.CLI;

public static class ConfigCommand
{
    public static async Task<int> Get(StorageDatabase store, CancellationToken cancellationToken = default)
        => Print(await new BotDatabase(store.Options).GetConfigAsync(cancellationToken));

    private static int Print(BotConfig botConfig)
    {
        int[] widths = [30, 52];
        Console.Out.WriteTableBorder(widths);
        Console.Out.WriteTableRow(widths, ["Key", "Value"]);
        Console.Out.WriteTableBorder(widths);
        Console.Out.WriteTableRow(widths, ["Version", botConfig.Version.ToString()]);
        Console.Out.WriteTableRow(widths, ["BotToken", botConfig.BotToken]);
        Console.Out.WriteTableRow(widths, ["ServiceName", botConfig.ServiceName]);
        Console.Out.WriteTableRow(widths, ["UsersCanSeeAllUsers", botConfig.UsersCanSeeAllUsers.ToString()]);
        Console.Out.WriteTableRow(widths, ["UsersCanSeeAllGroups", botConfig.UsersCanSeeAllGroups.ToString()]);
        Console.Out.WriteTableRow(widths, ["UsersCanSeeGroupDataUsage", botConfig.UsersCanSeeGroupDataUsage.ToString()]);
        Console.Out.WriteTableRow(widths, ["UsersCanSeeGroupDataLimit", botConfig.UsersCanSeeGroupDataLimit.ToString()]);
        Console.Out.WriteTableRow(widths, ["AllowChatAssociation", botConfig.AllowChatAssociation.ToString()]);
        Console.Out.WriteTableBorder(widths);
        return 0;
    }

    public static async Task<int> Set(string? botToken, string? serviceName, bool? usersCanSeeAllUsers, bool? usersCanSeeAllGroups, bool? usersCanSeeGroupDataUsage, bool? usersCanSeeGroupDataLimit, bool? allowChatAssociation, StorageDatabase store, CancellationToken cancellationToken = default)
    {
        await new BotDatabase(store.Options).SetConfigAsync(record =>
        {
            if (!string.IsNullOrEmpty(botToken))
                record.BotToken = botToken;
            if (!string.IsNullOrEmpty(serviceName))
                record.ServiceName = serviceName;
            if (usersCanSeeAllUsers is bool canSeeUsers)
                record.UsersCanSeeAllUsers = canSeeUsers;
            if (usersCanSeeAllGroups is bool canSeeGroups)
                record.UsersCanSeeAllGroups = canSeeGroups;
            if (usersCanSeeGroupDataUsage is bool canSeeGroupDataUsage)
                record.UsersCanSeeGroupDataUsage = canSeeGroupDataUsage;
            if (usersCanSeeGroupDataLimit is bool canSeeGroupDataLimit)
                record.UsersCanSeeGroupDataLimit = canSeeGroupDataLimit;
            if (allowChatAssociation is bool allowLinking)
                record.AllowChatAssociation = allowLinking;
        }, cancellationToken);
        return 0;
    }
}
