using ShadowsocksUriGenerator.Data;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Rescue.CLI;

[JsonSerializable(typeof(Users))]
[JsonSerializable(typeof(Nodes))]
[JsonSourceGenerationOptions(
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    IgnoreReadOnlyProperties = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    WriteIndented = true)]
public partial class LegacyDataJsonSerializerContext : JsonSerializerContext
{
}
