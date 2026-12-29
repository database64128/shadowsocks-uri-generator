using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Buffers.Text;
using System.CommandLine;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.CLI;

internal static class TelegramCommands
{
    public static Command Create(Func<CancellationToken, Task<StorageDatabase>> openStore)
    {
        var telegramId = new Argument<long>("telegram-user-id") { Description = "Telegram user ID of the existing association." };

        var associationList = new Command("list", "List Telegram associations.");
        associationList.Aliases.Add("l");
        associationList.Aliases.Add("ls");
        associationList.SetAction(async (_, ct) => await RunTelegramStoreAsync(openStore, async store =>
        {
            var associations = await store.ListAssociationsAsync(ct);
            Console.WriteLine($"Associations: {associations.Count}");
            if (associations.Count == 0)
                return 0;

            var rows = associations.Select(x => (
                TelegramUserId: x.TelegramUserId.ToString(),
                UserId: x.UserId.ToString(),
                User: x.UserName ?? "(unknown user)")).ToArray();
            int[] widths =
            [
                ConsoleHelper.MeasureTableColumn("Telegram User ID", rows.Select(x => x.TelegramUserId)),
                ConsoleHelper.MeasureTableColumn("User ID", rows.Select(x => x.UserId)),
                ConsoleHelper.MeasureTableColumn("User", rows.Select(x => x.User)),
            ];
            ReadOnlySpan<TableColumnAlignment> alignments =
            [
                TableColumnAlignment.Right,
                TableColumnAlignment.Right,
                TableColumnAlignment.Left,
            ];
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(widths, ["Telegram User ID", "User ID", "User"], alignments);
            Console.Out.WriteTableBorder(widths);
            foreach (var row in rows)
                Console.Out.WriteTableRow(widths, [row.TelegramUserId, row.UserId, row.User], alignments);
            Console.Out.WriteTableBorder(widths);
            return 0;
        }, ct));

        var associationRemove = new Command("remove", "Remove a Telegram association.") { telegramId };
        associationRemove.Aliases.Add("rm");
        associationRemove.Aliases.Add("del");
        associationRemove.Aliases.Add("delete");
        associationRemove.SetAction(async (result, ct) => await RunTelegramStoreAsync(openStore, async store =>
        {
            var id = result.GetValue(telegramId);
            if (id <= 0)
            {
                Console.Error.WriteLine("Telegram user ID must be positive.");
                return 1;
            }
            if (!await store.RemoveAssociationAsync(id, ct))
            {
                Console.Error.WriteLine("Telegram user is not associated.");
                return 1;
            }
            Console.WriteLine("Telegram association removed.");
            return 0;
        }, ct));

        var association = new Command("association", "Inspect and remove Telegram associations.")
        {
            associationList,
            associationRemove,
        };
        association.Aliases.Add("assoc");

        var generateWebhookSecret = new Command(
            "generate-webhook-secret",
            "Generate a cryptographically random Telegram bot webhook secret token.");
        generateWebhookSecret.SetAction(_ =>
        {
            Span<byte> bytes = stackalloc byte[32];
            RandomNumberGenerator.Fill(bytes);
            string secret = Base64Url.EncodeToString(bytes);
            Console.WriteLine($"Webhook secret token: {secret}");
            Console.WriteLine("Set TelegramBotWebhook:SecretToken in appsettings.json (or TelegramBotWebhook__SecretToken) and keep it secret.");
        });

        var command = new Command("telegram", "Manage Telegram bot associations and secrets.")
        {
            association,
            generateWebhookSecret,
        };
        command.Aliases.Add("tg");
        return command;
    }

    private static Task<int> RunTelegramStoreAsync(
        Func<CancellationToken, Task<StorageDatabase>> openStore,
        Func<TelegramStore, Task<int>> action,
        CancellationToken ct) =>
        ManagementTokenCommands.RunStoreAsync(openStore, store => action(new TelegramStore(store.Options)), "Telegram operation failed", ct);
}
