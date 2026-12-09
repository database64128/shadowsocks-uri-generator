using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal static class NewDatabaseWriter
{
    public static async Task<int> WriteAsync(string databasePath, Users users, Nodes nodes, Settings settings, BotData? bot, CancellationToken cancellationToken)
    {
        try
        {
            await NewDatabase.CreateAsync(databasePath, async (store, token) =>
            {
                await using var db = new StorageContext(store.Options);
                await using var transaction = await db.Database.BeginTransactionAsync(token);
                await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON", token);
                var revision = await db.Revisions.SingleAsync(x => x.Id == 1, token);
                revision.Revision = 1;
                revision.NextUserId = users.NextUserId;
                RecordMapper.AddUsers(db, users);
                RecordMapper.AddNodes(db, nodes, users);
                var settingsRecord = await db.Settings.SingleAsync(x => x.Id == 1, token);
                db.Entry(settingsRecord).CurrentValues.SetValues(RecordMapper.ToRecord(settings));
                if (bot is not null)
                {
                    db.BotSettings.Add(new BotSettingsRecord
                    {
                        Id = 1,
                        BotToken = bot.BotToken,
                        ServiceName = bot.ServiceName,
                        UsersCanSeeAllUsers = bot.UsersCanSeeAllUsers,
                        UsersCanSeeAllGroups = bot.UsersCanSeeAllGroups,
                        UsersCanSeeGroupDataUsage = bot.UsersCanSeeGroupDataUsage,
                        UsersCanSeeGroupDataLimit = bot.UsersCanSeeGroupDataLimit,
                        AllowChatAssociation = bot.AllowChatAssociation,
                    });
                    var userIds = users.UserDict.Values.Select(x => x.Id).ToHashSet();
                    foreach (var (telegramId, userId) in bot.ChatAssociations)
                        if (userIds.Contains(userId))
                            db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = telegramId, UserId = userId });
                }
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
            }, cancellationToken);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or SqliteException or DbUpdateException)
        {
            Console.Error.WriteLine($"Failed to create SQLite database: {ex.Message}");
            if (ex.InnerException is not null)
                Console.Error.WriteLine($"Cause: {ex.InnerException.Message}");
            return 1;
        }
    }
}
