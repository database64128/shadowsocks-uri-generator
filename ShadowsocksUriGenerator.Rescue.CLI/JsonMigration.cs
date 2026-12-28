using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal static class JsonMigration
{
    public static async Task<int> RunAsync(string sourceDir, string databasePath, CancellationToken cancellationToken)
    {
        string stage = "locating legacy files";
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

            stage = "reading Users.json";
            var users = File.Exists(usersPath) ? await ReadAsync(usersPath, LegacyJsonSerializerContext.Default.LegacyUsersDocument, cancellationToken) : new LegacyUsersDocument();
            stage = "reading Nodes.json";
            var nodes = File.Exists(nodesPath) ? await ReadAsync(nodesPath, LegacyJsonSerializerContext.Default.LegacyNodesDocument, cancellationToken) : new LegacyNodesDocument();
            stage = "reading Settings.json";
            var settings = File.Exists(settingsPath) ? await ReadAsync(settingsPath, LegacyJsonSerializerContext.Default.LegacySettingsDocument, cancellationToken) : new LegacySettingsDocument();
            stage = "reading TelegramBotConfig.json";
            LegacyBotConfigDocument? bot = File.Exists(botPath) ? await ReadAsync(botPath, LegacyJsonSerializerContext.Default.LegacyBotConfigDocument, cancellationToken) : null;

            stage = "validating Users.json";
            users.Update();
            users.ValidateDeliverySecrets();
            stage = "validating Nodes.json";
            nodes.Update();
            stage = "resolving owner references";
            users.ResolveOwnerReferences(nodes);
            users.InferGroupVisibility(nodes);
            stage = "validating Settings.json";
            settings.Update();
            if (File.Exists(settingsPath)
                && (settings.ServiceRunIntervalSecs != 900 || !settings.ServicePullFromServers || settings.ServiceDeployToServers))
            {
                Console.Error.WriteLine(
                    $"Warning: Settings.json contains non-default scheduled task settings " +
                    $"(ServiceRunIntervalSecs={settings.ServiceRunIntervalSecs}, ServicePullFromServers={settings.ServicePullFromServers}, ServiceDeployToServers={settings.ServiceDeployToServers}) " +
                    "which are no longer stored in SQLite; configure them under 'ScheduledTasks' in Server appsettings.json.");
            }
            if (bot is not null)
            {
                stage = "validating TelegramBotConfig.json";
                bot.Update();
            }

            stage = "resolving Telegram chat associations";
            var associations = new Dictionary<long, int>();
            if (bot is not null)
                foreach (var (telegramId, secret) in bot.ChatAssociations)
                {
                    if (users.TryResolveUserId(secret, $"TelegramBotConfig.json association for Telegram user {telegramId}", out int userId))
                        associations.Add(telegramId, userId);
                    else
                        Console.Error.WriteLine($"Warning: skipped TelegramBotConfig.json association for Telegram user {telegramId}: the referenced user is missing from Users.json.");
                }

            stage = "writing SQLite database";
            int result = await NewDatabaseWriter.WriteAsync(
                databasePath,
                users,
                nodes,
                settings,
                bot is null ? null : associations,
                cancellationToken);
            if (result == 0)
            {
                Console.WriteLine($"Imported legacy data into {databasePath}. The source files were not modified.");
                if (bot is not null)
                    Console.WriteLine("Telegram chat associations were imported into SQLite. Configure bot settings under TelegramBot in appsettings.json.");
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            Console.Error.WriteLine($"Migration failed during {stage}: {ex.Message}");
            return 1;
        }
    }

    private static async Task<T> ReadAsync<T>(string path, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken) where T : class
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken)
            ?? throw new InvalidDataException($"No data in {path}.");
    }
}
