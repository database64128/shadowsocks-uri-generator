using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Storage;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal static class JsonMigration
{
    private static readonly JsonSerializerOptions LegacyJsonOptions = new()
    {
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static async Task<int> RunAsync(string sourceDir, string databasePath, CancellationToken cancellationToken)
    {
        try
        {
            if (!Directory.Exists(sourceDir))
                throw new DirectoryNotFoundException($"Source directory not found: {sourceDir}");
            string usersPath = Path.Combine(sourceDir, "Users.json");
            string nodesPath = Path.Combine(sourceDir, "Nodes.json");
            string settingsPath = Path.Combine(sourceDir, "Settings.json");
            string botPath = Path.Combine(sourceDir, "TelegramBotConfig.json");
            if (!File.Exists(usersPath) && !File.Exists(nodesPath) && !File.Exists(settingsPath) && !File.Exists(botPath))
                throw new InvalidDataException("The source directory contains no legacy data files.");

            var users = File.Exists(usersPath) ? await ReadAsync<LegacyUsersDocument>(usersPath, x => x.Version = 0, cancellationToken) : new LegacyUsersDocument();
            var nodes = File.Exists(nodesPath) ? await ReadAsync<LegacyNodesDocument>(nodesPath, x => x.Version = 0, cancellationToken) : new LegacyNodesDocument();
            var settings = File.Exists(settingsPath) ? await ReadAsync<LegacySettingsDocument>(settingsPath, x => x.Version = 0, cancellationToken) : new LegacySettingsDocument();
            BotConfig? bot = File.Exists(botPath) ? await ReadAsync<BotConfig>(botPath, x => x.Version = 0, cancellationToken) : null;
            users.Update();
            users.ValidateDeliverySecrets();
            nodes.Update();
            users.ResolveOwnerReferences(nodes);
            users.InferGroupVisibility(nodes);
            settings.Update();
            if (bot is not null)
            {
                if (bot.Version < 0 || bot.Version > BotConfig.DefaultVersion)
                    throw new InvalidDataException($"Unsupported TelegramBotConfig.json version {bot.Version}.");
                bot.UpdateBotConfig();
            }

            var associations = new Dictionary<long, int>();
            if (bot is not null)
                foreach (var (telegramId, secret) in bot.ChatAssociations)
                    associations.Add(telegramId, users.ResolveUserId(secret));
            BotData? botData = bot is null ? null : new BotData
            {
                BotToken = bot.BotToken,
                ServiceName = bot.ServiceName,
                UsersCanSeeAllUsers = bot.UsersCanSeeAllUsers,
                UsersCanSeeAllGroups = bot.UsersCanSeeAllGroups,
                UsersCanSeeGroupDataUsage = bot.UsersCanSeeGroupDataUsage,
                UsersCanSeeGroupDataLimit = bot.UsersCanSeeGroupDataLimit,
                AllowChatAssociation = bot.AllowChatAssociation,
                ChatAssociations = associations,
            };
            int result = await NewDatabaseWriter.WriteAsync(databasePath, users, nodes, settings, botData, cancellationToken);
            if (result == 0)
                Console.WriteLine($"Imported legacy data into {databasePath}. The source files were not modified.");
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine($"Migration failed: {ex.Message}");
            return 1;
        }
    }

    private static async Task<T> ReadAsync<T>(string path, Action<T> markLegacy, CancellationToken cancellationToken) where T : class
    {
        await using var stream = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }, cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Expected a JSON object in {path}.");
        var value = document.RootElement.Deserialize<T>(LegacyJsonOptions) ?? throw new InvalidDataException($"No data in {path}.");
        if (!document.RootElement.TryGetProperty("Version", out _))
            markLegacy(value);
        return value;
    }
}
