using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class ManagementTokenCommands
{
    public static async Task<string> TokenListAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(context.Argument))
            return await context.ReplyPlainAsync(context.Usage(), cancellationToken, "invalid arguments");

        var result = await new ManagementTokenStore(context.DatabaseOptions).ListForTelegramAsync(context.TelegramUserId!.Value, cancellationToken);
        var reply = result.Status == ManagementTokenStatus.Success
            ? result.Value!.Count == 0 ? "No management tokens." : "Management tokens:\n" + string.Join("\n", result.Value)
            : Describe(result.Status);
        return await context.ReplyPlainAsync(reply, cancellationToken, "handled");
    }

    public static async Task<string> TokenAddAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        var parts = Split(context.Argument);
        if (parts.Length != 2 || parts[1].Length != 64 || !parts[1].All(char.IsAsciiHexDigit))
            return await context.ReplyPlainAsync(context.Usage("<name> <sha256>"), cancellationToken, "invalid arguments");

        var status = await new ManagementTokenStore(context.DatabaseOptions)
            .CreateForTelegramAsync(context.TelegramUserId!.Value, parts[0], parts[1].ToLowerInvariant(), cancellationToken);
        return await context.ReplyPlainAsync(Describe(status), cancellationToken, "handled");
    }

    public static async Task<string> TokenGenerateAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        var parts = Split(context.Argument);
        if (parts.Length != 2 || parts[1] != "confirm")
        {
            return await context.ReplyPlainAsync(
                $"Server-side generation exposes the token to the server and Telegram; Telegram bot chats are not end-to-end encrypted. For better security generate a token locally and use /token_add <name> <sha256>. To accept this risk use {context.CommandInvocation} <name> confirm.",
                cancellationToken,
                "confirmation required");
        }

        var (token, hash) = ManagementToken.Generate();
        var status = await new ManagementTokenStore(context.DatabaseOptions)
            .CreateForTelegramAsync(context.TelegramUserId!.Value, parts[0], hash, cancellationToken);
        if (status != ManagementTokenStatus.Success)
            return await context.ReplyPlainAsync(Describe(status), cancellationToken, "handled");
        var reply = ChatHelper.EscapeMarkdownV2Plaintext("Management token (shown once): ")
            + $"`{ChatHelper.EscapeMarkdownV2CodeBlock(token)}`\n"
            + ChatHelper.EscapeMarkdownV2Plaintext("Save it securely. It was generated on the server and sent through Telegram; revoke it if exposed.");
        return await context.ReplyAsync(reply, cancellationToken, "handled");
    }

    public static async Task<string> TokenRevokeAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        var parts = Split(context.Argument);
        if (parts.Length != 1)
            return await context.ReplyPlainAsync(context.Usage("<name>"), cancellationToken, "invalid arguments");

        var status = await new ManagementTokenStore(context.DatabaseOptions)
            .RevokeForTelegramAsync(context.TelegramUserId!.Value, parts[0], cancellationToken);
        return await context.ReplyPlainAsync(Describe(status), cancellationToken, "handled");
    }

    private static string[] Split(string? argument) =>
        (argument ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Describe(ManagementTokenStatus status) => status switch
    {
        ManagementTokenStatus.Success => "Done.",
        ManagementTokenStatus.NotLinked => "Link your account first with /link.",
        ManagementTokenStatus.UserNotFound or ManagementTokenStatus.AmbiguousUser => "Your linked user does not exist or is ambiguous; contact the administrator.",
        ManagementTokenStatus.TokenNotFound => "Token not found.",
        ManagementTokenStatus.DuplicateName => "A token with that name already exists.",
        ManagementTokenStatus.DuplicateHash => "That token hash is already in use.",
        _ => throw new InvalidOperationException("Unexpected token operation result."),
    };
}
