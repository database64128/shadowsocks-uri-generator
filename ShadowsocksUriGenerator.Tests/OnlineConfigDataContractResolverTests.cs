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
    public async Task ResolverOrderAndOptionsDetermineSerialization()
    {
        var appended = new JsonOptions().SerializerOptions;
        appended.TypeInfoResolverChain.Add(OnlineConfigCamelCaseJsonSerializerContext.Default);
        appended.TypeInfoResolverChain.Add(OnlineConfigSnakeCaseJsonSerializerContext.Default);
        var appendedInfo = appended.GetTypeInfo(typeof(SIP008Config));
        await Assert.That(appendedInfo.OriginatingResolver).IsNotEqualTo(OnlineConfigSnakeCaseJsonSerializerContext.Default);

        var prepended = new JsonOptions().SerializerOptions;
        prepended.TypeInfoResolverChain.Insert(0, OnlineConfigSnakeCaseJsonSerializerContext.Default);
        prepended.TypeInfoResolverChain.Insert(0, OnlineConfigCamelCaseJsonSerializerContext.Default);
        var generatedInfo = prepended.GetTypeInfo(typeof(SIP008Config));
        await Assert.That(generatedInfo.OriginatingResolver).IsEqualTo(OnlineConfigSnakeCaseJsonSerializerContext.Default);
        var value = new SIP008Config { BytesUsed = 42 };
        var commonJson = JsonSerializer.Serialize(value, prepended);
        await Assert.That(commonJson).Contains("\"bytesUsed\":42");
        await Assert.That(commonJson.Contains("\"bytes_used\"", StringComparison.Ordinal)).IsFalse();

        var snakeOptions = new JsonSerializerOptions(prepended) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var context = new OnlineConfigSnakeCaseJsonSerializerContext(snakeOptions);
        var snakeJson = JsonSerializer.Serialize(value, context.SIP008Config);
        await Assert.That(snakeJson).Contains("\"bytes_used\":42");
        await Assert.That(snakeJson.Contains("\"bytesUsed\"", StringComparison.Ordinal)).IsFalse();
    }
}
