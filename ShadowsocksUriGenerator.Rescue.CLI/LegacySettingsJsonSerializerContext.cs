using ShadowsocksUriGenerator;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Rescue.CLI;

[JsonSerializable(typeof(Settings))]
[JsonSourceGenerationOptions(
    AllowTrailingCommas = true,
    IgnoreReadOnlyProperties = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    WriteIndented = true)]
public partial class LegacySettingsJsonSerializerContext : JsonSerializerContext
{
}
