using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using ShadowsocksUriGenerator.OnlineConfig;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Server.Utils;

/// <summary>
/// Mirrors the serializer contexts used by the online-config endpoints. These types deliberately
/// use snake_case while the rest of the API uses camelCase.
/// </summary>
public sealed class OnlineConfigSchemaTransformer : IOpenApiSchemaTransformer
{
    private static readonly HashSet<Type> s_snakeCaseTypes =
    [
        typeof(SIP008Config),
        typeof(SIP008Server),
        typeof(SingBoxConfig),
        typeof(SingBoxOutboundConfig),
        typeof(SingBoxMultiplexConfig),
    ];

    public Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        if (!s_snakeCaseTypes.Contains(context.JsonTypeInfo.Type) || schema.Properties is null)
            return Task.CompletedTask;

        var properties = schema.Properties.ToArray();
        schema.Properties.Clear();
        foreach (var (name, property) in properties)
            schema.Properties[JsonNamingPolicy.SnakeCaseLower.ConvertName(name)] = property;

        if (schema.Required is { Count: > 0 } required)
        {
            var names = required.ToArray();
            required.Clear();
            foreach (string name in names)
                required.Add(JsonNamingPolicy.SnakeCaseLower.ConvertName(name));
        }
        return Task.CompletedTask;
    }
}
