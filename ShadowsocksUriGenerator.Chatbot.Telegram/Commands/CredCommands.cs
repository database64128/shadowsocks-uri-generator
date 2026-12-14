using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Text;
using System.Text.Json;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class CredCommands
{
    public static async Task<string> GetSsLinksAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        string? group = context.Argument is null ? null : ChatHelper.NormalizeGroupArgument(context.Argument);
        string[] groups = string.IsNullOrEmpty(group) ? [] : [group];
        var lookup = await new OnlineConfigDatabase(context.DatabaseOptions).LookupAsync(
            user.DeliverySecret, groups, [], [], [], cancellationToken);
        if (lookup.Status == OnlineConfigLookupStatus.InvalidGroup)
        {
            if (context.Config.UsersCanSeeAllGroups)
                return await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group");
            return await context.ReplyAsync(@"No links are available for you\.", cancellationToken);
        }
        if (lookup.Status != OnlineConfigLookupStatus.Success)
            return await context.ReplyAsync(@"No links are available for you\.", cancellationToken);

        var uris = lookup.Servers?.Select(x => x.ToUri().AbsoluteUri).ToArray() ?? [];
        if (uris.Length == 0)
            return await context.ReplyAsync(@"No links are available for you\.", cancellationToken);
        _ = await context.BotClient.SendPossiblyLongTextMessageAsync(
            context.Message.Chat.Id,
            string.Join(Environment.NewLine, uris),
            linkPreviewOptions: new() { IsDisabled = true, },
            replyParameters: context.Message,
            cancellationToken: cancellationToken);
        return "success";
    }

    public static async Task<string> GetOnlineConfigLinksAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        var settings = await context.Database.GetApiSettingsAsync(cancellationToken);
        if (settings is null || string.IsNullOrEmpty(settings.ApiServerBaseUrl) || string.IsNullOrEmpty(settings.ApiServerSecretPath))
            return await context.ReplyAsync(@"The API server is not configured\.", cancellationToken, "not configured");

        var builder = new StringBuilder();
        OOCv1ApiToken token = new(1, settings.ApiServerBaseUrl, settings.ApiServerSecretPath, user.DeliverySecret, null);
        string tokenString = JsonSerializer.Serialize(token, OnlineConfigCamelCaseJsonSerializerContext.Default.OOCv1ApiToken);
        builder.AppendLine($"OOCv1 API Token: `{ChatHelper.EscapeMarkdownV2CodeBlock(tokenString)}`");
        builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"OOCv1 API URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/ooc/v1/{user.DeliverySecret}"));
        builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"Shadowsocks Go Client Config URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/shadowsocks-go/clients/{user.DeliverySecret}"));
        builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"Sing Box Outbound Config URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/sing-box/outbounds/{user.DeliverySecret}"));
        builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"SIP008 Delivery URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/sip008/{user.DeliverySecret}"));
        builder.AppendLine();
        builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"Swagger UI URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/swagger/"));
        builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"ReDoc UI URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/api-docs/"));

        _ = await context.BotClient.SendPossiblyLongTextMessageAsync(
            context.Message.Chat.Id,
            builder.ToString(),
            parseMode: ParseMode.MarkdownV2,
            linkPreviewOptions: new() { IsDisabled = true, },
            replyParameters: context.Message,
            cancellationToken: cancellationToken);
        return "success";
    }

    public static async Task<string> GetCredentialsAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        string? group = context.Argument is null ? null : ChatHelper.NormalizeGroupArgument(context.Argument);
        var credentials = await context.Database.ListCredentialsAsync(user.Name, group, cancellationToken);
        var builder = new StringBuilder();
        builder.AppendLine("```");
        builder.AppendLine($"{"Credentials",-16}{credentials.Length}");
        if (credentials.Length > 0)
        {
            var rows = credentials.Select(credential => (
                Group: ChatHelper.EscapeMarkdownV2CodeBlock(credential.Group),
                Method: ChatHelper.EscapeMarkdownV2CodeBlock(credential.Method),
                Password: ChatHelper.EscapeMarkdownV2CodeBlock(credential.Password))).ToArray();
            int[] widths =
            [
                ConsoleHelper.MeasureTableColumn("Group", rows.Select(x => x.Group)),
                ConsoleHelper.MeasureTableColumn("Method", rows.Select(x => x.Method)),
                ConsoleHelper.MeasureTableColumn("Password", rows.Select(x => x.Password)),
            ];
            builder.AppendLine();
            using var writer = new StringWriter(builder);
            writer.WriteTableBorder(widths);
            writer.WriteTableRow(widths, ["Group", "Method", "Password"]);
            writer.WriteTableBorder(widths);
            foreach (var (Group, Method, Password) in rows)
                writer.WriteTableRow(widths, [Group, Method, Password]);
            writer.WriteTableBorder(widths);
        }
        builder.AppendLine("```");

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }
}
