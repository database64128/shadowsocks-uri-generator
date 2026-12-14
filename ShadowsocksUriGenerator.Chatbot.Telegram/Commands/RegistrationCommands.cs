using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class RegistrationCommands
{
    public static async Task<string> RegisterAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (!CommandArguments.TryTokenize(context.Argument, out var parts, out var tokenError))
            return await context.ReplyPlainAsync(tokenError!, cancellationToken, "invalid arguments");
        if (parts.Count != 2 || string.IsNullOrEmpty(parts[0]) || string.IsNullOrEmpty(parts[1]))
            return await context.ReplyPlainAsync("Invalid request. Use /register <username> <registration-token>.", cancellationToken, "invalid arguments");
        if (!context.Config.AllowChatAssociation)
            return await context.ReplyPlainAsync(Describe(RegistrationTokenStatus.Disabled), cancellationToken, "handled");

        var result = await new RegistrationTokenStore(context.DatabaseOptions)
            .RedeemRegistrationAsync(parts[1], parts[0], context.TelegramUserId!.Value, cancellationToken);
        if (result.Status != RegistrationTokenStatus.Success)
            return await context.ReplyPlainAsync(Describe(result.Status), cancellationToken, "handled");
        var reply = ChatHelper.EscapeMarkdownV2Plaintext("Registration complete; your account is linked. User ID: ")
            + $"`{result.UserId}`"
            + ChatHelper.EscapeMarkdownV2Plaintext(". Management token (shown once): ")
            + $"`{ChatHelper.EscapeMarkdownV2CodeBlock(result.ManagementToken!)}`\n"
            + ChatHelper.EscapeMarkdownV2Plaintext("Keep it secure. The token was generated on the server and sent through Telegram, whose bot chats are not end-to-end encrypted.");
        return await context.ReplyAsync(reply, cancellationToken, "handled");
    }

    public static async Task<string> LinkAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        var parts = Split(context.Argument);
        if (parts.Length != 1)
            return await context.ReplyPlainAsync("Invalid request. Use /link <link-token>.", cancellationToken, "invalid arguments");
        if (!context.Config.AllowChatAssociation)
            return await context.ReplyPlainAsync(Describe(RegistrationTokenStatus.Disabled), cancellationToken, "handled");

        var result = await new RegistrationTokenStore(context.DatabaseOptions)
            .RedeemBotLinkAsync(parts[0], context.TelegramUserId!.Value, cancellationToken);
        var reply = result.Status == RegistrationTokenStatus.Success ? "Your account is linked." : Describe(result.Status);
        return await context.ReplyPlainAsync(reply, cancellationToken, "handled");
    }

    public static async Task<string> RotateDeliveryAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        var result = await new RegistrationTokenStore(context.DatabaseOptions)
            .RotateDeliverySecretForTelegramAsync(context.TelegramUserId!.Value, cancellationToken);
        if (result.Status != RegistrationTokenStatus.Success)
            return await context.ReplyPlainAsync(Describe(result.Status), cancellationToken, "handled");
        var reply = ChatHelper.EscapeMarkdownV2Plaintext("Your delivery secret is now ")
            + $"`{ChatHelper.EscapeMarkdownV2CodeBlock(result.DeliverySecret!)}`"
            + ChatHelper.EscapeMarkdownV2Plaintext(". Existing online config links no longer work. Use /get_online_config_links for replacement URLs.");
        return await context.ReplyAsync(reply, cancellationToken, "handled");
    }

    private static string[] Split(string? argument) =>
        (argument ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Describe(RegistrationTokenStatus status) => status switch
    {
        RegistrationTokenStatus.InvalidToken or RegistrationTokenStatus.Expired => "The token is invalid or expired.",
        RegistrationTokenStatus.InvalidUsername => "Invalid username.",
        RegistrationTokenStatus.UsernameTaken => "That username is already in use.",
        RegistrationTokenStatus.ChatAlreadyLinked => "This Telegram account is already linked. Use /unlink before linking a different user.",
        RegistrationTokenStatus.UserAlreadyLinked => "That user is already linked to another Telegram account.",
        RegistrationTokenStatus.Disabled => "The administrator has disabled Telegram association.",
        RegistrationTokenStatus.InvalidTelegramId => "Invalid Telegram account.",
        RegistrationTokenStatus.NotLinked => "Link your account using a one-time link token first.",
        RegistrationTokenStatus.UserNotFound => "The linked user no longer exists.",
        _ => throw new InvalidOperationException($"Unexpected registration result: {status}."),
    };
}
