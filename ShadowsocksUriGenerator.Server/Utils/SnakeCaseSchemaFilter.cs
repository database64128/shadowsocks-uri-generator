using Microsoft.OpenApi;
using ShadowsocksUriGenerator.OnlineConfig;
using Swashbuckle.AspNetCore.SwaggerGen;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Server.Utils;

public sealed class SnakeCaseSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (context.Type != typeof(SIP008Config) &&
            context.Type != typeof(SIP008Server) &&
            context.Type != typeof(SingBoxConfig) &&
            context.Type != typeof(SingBoxOutboundConfig) &&
            context.Type != typeof(SingBoxMultiplexConfig))
        {
            return;
        }

        if (schema.Properties is null)
            return;

        foreach (var property in context.Type.GetProperties())
        {
            var explicitName = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name;
            var currentName = explicitName ?? JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            var actualName = explicitName ?? JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name);
            if (currentName == actualName || !schema.Properties.Remove(currentName, out var propertySchema))
                continue;

            schema.Properties.Add(actualName, propertySchema);
            if (schema.Required?.Remove(currentName) == true)
                schema.Required.Add(actualName);
        }
    }
}
