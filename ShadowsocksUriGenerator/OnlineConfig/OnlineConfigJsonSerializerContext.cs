using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

/// <summary>Source-generated JSON serializer context for camelCase online configuration models.</summary>
[JsonSerializable(typeof(OOCv1ApiToken))]
[JsonSerializable(typeof(OOCv1ShadowsocksConfig))]
[JsonSerializable(typeof(ShadowsocksGoConfig))]
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    IgnoreReadOnlyProperties = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public partial class OnlineConfigCamelCaseJsonSerializerContext : JsonSerializerContext
{
}

/// <summary>Source-generated JSON serializer context for snake_case online configuration models.</summary>
[JsonSerializable(typeof(SingBoxConfig))]
[JsonSerializable(typeof(SIP008Config))]
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    IgnoreReadOnlyProperties = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public partial class OnlineConfigSnakeCaseJsonSerializerContext : JsonSerializerContext
{
}
