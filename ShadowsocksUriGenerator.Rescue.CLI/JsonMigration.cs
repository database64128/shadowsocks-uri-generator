using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal static class JsonMigration
{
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

            var users = File.Exists(usersPath) ? await ReadAsync(usersPath, LegacyDataJsonSerializerContext.Default.Users, x => x.Version = 0, cancellationToken) : new Users();
            using var nodes = File.Exists(nodesPath) ? await ReadAsync(nodesPath, LegacyDataJsonSerializerContext.Default.Nodes, x => x.Version = 0, cancellationToken) : new Nodes();
            var settings = File.Exists(settingsPath) ? await ReadAsync(settingsPath, LegacySettingsJsonSerializerContext.Default.Settings, x => x.Version = 0, cancellationToken) : new Settings();
            BotConfig? bot = File.Exists(botPath) ? await ReadAsync(botPath, LegacyBotConfigJsonSerializerContext.Default.BotConfig, x => x.Version = 0, cancellationToken) : null;
            users.UpdateUsers();
            users.EnsureIdentityIds();
            users.ValidateLegacyDeliverySecrets();
            nodes.UpdateNodes();
            users.MigrateLegacyOwnerReferences(nodes);
            GroupMembershipSynchronizer.InferLegacyVisibility(users, nodes);
            settings.UpdateSettings();
            if (bot is not null)
            {
                if (bot.Version < 0 || bot.Version > BotConfig.DefaultVersion)
                    throw new InvalidDataException($"Unsupported TelegramBotConfig.json version {bot.Version}.");
                bot.UpdateBotConfig();
            }

            var associations = new Dictionary<long, int>();
            if (bot is not null)
                foreach (var (telegramId, secret) in bot.ChatAssociations)
                    if (users.TryGetUserIdByLegacyDeliverySecret(secret, out int userId))
                        associations.Add(telegramId, userId);
                    else
                        throw new InvalidDataException("Legacy Telegram association has no matching user.");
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
            var snapshot = new StorageSnapshot(0, users, nodes, settings);
            int result = await NewDatabaseWriter.WriteAsync(databasePath, snapshot, botData, cancellationToken);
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

    private static async Task<T> ReadAsync<T>(string path, JsonTypeInfo<T> typeInfo, Action<T> markLegacy, CancellationToken cancellationToken) where T : class
    {
        await using var stream = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }, cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Expected a JSON object in {path}.");
        var value = document.RootElement.Deserialize(typeInfo) ?? throw new InvalidDataException($"No data in {path}.");
        if (!document.RootElement.TryGetProperty("Version", out _))
            markLegacy(value);
        return value;
    }
}
