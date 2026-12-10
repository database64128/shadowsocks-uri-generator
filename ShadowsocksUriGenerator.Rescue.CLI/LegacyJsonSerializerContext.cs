using ShadowsocksUriGenerator.Chatbot.Telegram;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Rescue.CLI;

[JsonSourceGenerationOptions(
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    IgnoreReadOnlyProperties = true,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    PropertyNameCaseInsensitive = false)]
[JsonSerializable(typeof(LegacyUsersDocument))]
[JsonSerializable(typeof(LegacyNodesDocument))]
[JsonSerializable(typeof(LegacySettingsDocument))]
[JsonSerializable(typeof(BotConfig))]
internal partial class LegacyJsonSerializerContext : JsonSerializerContext;
