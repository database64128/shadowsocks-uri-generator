using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Server.Utils;
using Swashbuckle.AspNetCore.SwaggerGen;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public class OnlineConfigDataContractResolverTests
{
    [Test]
    public async Task ResolvesContractsUsingTheirActualNamingPolicies()
    {
        var options = new JsonOptions();
        options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        var snakeOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var resolver = new OnlineConfigDataContractResolver(Options.Create(options), new OnlineConfigSnakeCaseJsonSerializerContext(snakeOptions), Options.Create(new SchemaGeneratorOptions()));

        var sip = resolver.GetDataContractForType(typeof(SIP008Server));
        await Assert.That(sip.ObjectProperties.Select(property => property.Name)).Contains("server_port");
        await Assert.That(sip.ObjectProperties.Select(property => property.Name)).Contains("plugin_version");
        var sing = resolver.GetDataContractForType(typeof(SingBoxMultiplexConfig));
        await Assert.That(sing.ObjectProperties.Select(property => property.Name)).Contains("max_connections");
        var ooc = resolver.GetDataContractForType(typeof(OOCv1ShadowsocksConfig));
        await Assert.That(ooc.ObjectProperties.Select(property => property.Name)).Contains("bytesUsed");
    }

    [Test]
    public async Task SnakeCaseSerializationUsesGeneratedMetadata()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var context = new OnlineConfigSnakeCaseJsonSerializerContext(options);
        var json = JsonSerializer.Serialize(new SIP008Config { BytesUsed = 42 }, context.SIP008Config);
        await Assert.That(json).Contains("\"bytes_used\":42");
    }
}
