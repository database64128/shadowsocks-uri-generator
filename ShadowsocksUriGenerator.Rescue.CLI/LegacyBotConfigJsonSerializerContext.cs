using ShadowsocksUriGenerator.Chatbot.Telegram;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Rescue.CLI;

[JsonSerializable(typeof(BotConfig))]
[JsonSourceGenerationOptions(
    AllowTrailingCommas = true,
    IgnoreReadOnlyProperties = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    WriteIndented = true)]
public partial class LegacyBotConfigJsonSerializerContext : JsonSerializerContext
{
}
