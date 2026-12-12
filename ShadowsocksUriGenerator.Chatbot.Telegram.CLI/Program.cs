using ShadowsocksUriGenerator.Chatbot.Telegram.CLI;
using ShadowsocksUriGenerator.Storage;
using System.CommandLine;
using System.Text;

var botTokenOption = new Option<string?>("--bot-token")
{
    Description = "Telegram bot token.",
};
var serviceNameOption = new Option<string?>("--service-name")
{
    Description = "Service name. Will be displayed in the welcome message.",
};
var usersCanSeeAllUsersOption = new Option<bool?>("--users-can-see-all-users")
{
    Description = "Whether any registered user is allowed to see all registered users.",
};
var usersCanSeeAllGroupsOption = new Option<bool?>("--users-can-see-all-groups")
{
    Description = "Whether any registered user is allowed to see all groups.",
};
var usersCanSeeGroupDataUsageOption = new Option<bool?>("--users-can-see-group-data-usage")
{
    Description = "Whether users are allowed to query group data usage metrics.",
};
var usersCanSeeGroupDataLimitOption = new Option<bool?>("--users-can-see-group-data-limit")
{
    Description = "Whether users are allowed to see other group member's data limit.",
};
var allowChatAssociationOption = new Option<bool?>("--allow-chat-association")
{
    Description = "Whether Telegram association through /link in chat is allowed.",
};

var configGetCommand = new Command("get", "Get and print bot config.");

var configSetCommand = new Command("set", "Change bot config.")
        {
            botTokenOption,
            serviceNameOption,
            usersCanSeeAllUsersOption,
            usersCanSeeAllGroupsOption,
            usersCanSeeGroupDataUsageOption,
            usersCanSeeGroupDataLimitOption,
            allowChatAssociationOption,
        };

configGetCommand.SetAction(async (_, cancellationToken) =>
    await ConfigCommand.Get(await ApplicationDatabase.OpenAsync(Environment.CurrentDirectory, cancellationToken), cancellationToken));
configSetCommand.SetAction(async (parseResult, cancellationToken) =>
{
    var store = await ApplicationDatabase.OpenAsync(Environment.CurrentDirectory, cancellationToken);
    var botToken = parseResult.GetValue(botTokenOption);
    var serviceName = parseResult.GetValue(serviceNameOption);
    var usersCanSeeAllUsers = parseResult.GetValue(usersCanSeeAllUsersOption);
    var usersCanSeeAllGroups = parseResult.GetValue(usersCanSeeAllGroupsOption);
    var usersCanSeeGroupDataUsage = parseResult.GetValue(usersCanSeeGroupDataUsageOption);
    var usersCanSeeGroupDataLimit = parseResult.GetValue(usersCanSeeGroupDataLimitOption);
    var allowChatAssociation = parseResult.GetValue(allowChatAssociationOption);
    return await ConfigCommand.Set(botToken, serviceName, usersCanSeeAllUsers, usersCanSeeAllGroups, usersCanSeeGroupDataUsage, usersCanSeeGroupDataLimit, allowChatAssociation, store, cancellationToken);
});

var configCommand = new Command("config", "Print or change bot config.")
        {
            configGetCommand,
            configSetCommand,
        };

var rootCommand = new RootCommand("A Telegram bot for user interactions with Shadowsocks URI Generator.")
        {
            configCommand,
        };

Console.OutputEncoding = Encoding.UTF8;
await using var stdout = new StreamWriter(Console.OpenStandardOutput(), Console.OutputEncoding, 16 * 1024)
{
    AutoFlush = false,
};
Console.SetOut(stdout);
try
{
    return await rootCommand.Parse(args).InvokeAsync();
}
finally
{
    await stdout.FlushAsync();
}
