using Microsoft.OpenApi;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Server.Utils;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace ShadowsocksUriGenerator.Tests;

public class SnakeCaseSchemaFilterTests
{
    [Test]
    public async Task RenamesSnakeCasePropertiesAndRequiredNames()
    {
        var schema = new OpenApiSchema
        {
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["bytesUsed"] = new OpenApiSchema(),
                ["bytesRemaining"] = new OpenApiSchema(),
                ["username"] = new OpenApiSchema(),
            },
            Required = new HashSet<string> { "bytesUsed", "username" },
        };

        new SnakeCaseSchemaFilter().Apply(schema, new SchemaFilterContext(typeof(SIP008Config), null!, new SchemaRepository()));

        await Assert.That(schema.Properties.Keys).IsEquivalentTo(new[] { "bytes_used", "bytes_remaining", "username" });
        await Assert.That(schema.Required).IsEquivalentTo(new[] { "bytes_used", "username" });
    }

    [Test]
    public async Task LeavesCamelCaseModelsUnchanged()
    {
        var schema = new OpenApiSchema
        {
            Properties = new Dictionary<string, IOpenApiSchema> { ["bytesUsed"] = new OpenApiSchema() },
        };

        new SnakeCaseSchemaFilter().Apply(schema, new SchemaFilterContext(typeof(OOCv1ShadowsocksConfig), null!, new SchemaRepository()));

        await Assert.That(schema.Properties.Keys).IsEquivalentTo(new[] { "bytesUsed" });
    }

    [Test]
    public async Task RespectsExplicitJsonNames()
    {
        var schema = new OpenApiSchema
        {
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["server_port"] = new OpenApiSchema(),
                ["pluginVersion"] = new OpenApiSchema(),
            },
        };

        new SnakeCaseSchemaFilter().Apply(schema, new SchemaFilterContext(typeof(SIP008Server), null!, new SchemaRepository()));

        await Assert.That(schema.Properties.Keys).IsEquivalentTo(new[] { "server_port", "plugin_version" });
    }
}
