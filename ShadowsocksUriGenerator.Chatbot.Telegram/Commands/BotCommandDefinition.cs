using Telegram.Bot.Types;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

/// <summary>
/// One bot command: public metadata and its handler in the same entry.
/// </summary>
public sealed record BotCommandDefinition(
    string Name,
    string Description,
    bool PrivateOnly,
    bool Sensitive,
    Func<CommandContext, CancellationToken, Task<string>> HandlerAsync)
{
    public BotCommand ToBotCommand() => new()
    {
        Command = Name,
        Description = Description,
    };
}
