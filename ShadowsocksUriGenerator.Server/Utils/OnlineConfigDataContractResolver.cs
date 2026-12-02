using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.OnlineConfig;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace ShadowsocksUriGenerator.Server.Utils;

public sealed class OnlineConfigDataContractResolver : ISerializerDataContractResolver
{
    private readonly JsonSerializerDataContractResolver camelCase;
    private readonly JsonSerializerDataContractResolver snakeCase;

    public OnlineConfigDataContractResolver(IOptions<JsonOptions> jsonOptions, OnlineConfigSnakeCaseJsonSerializerContext snakeCaseJson, IOptions<SchemaGeneratorOptions> schemaOptions)
    {
        camelCase = new(jsonOptions.Value.SerializerOptions, schemaOptions.Value);
        snakeCase = new(snakeCaseJson.Options, schemaOptions.Value);
    }

    public DataContract GetDataContractForType(Type type) =>
        (type == typeof(SIP008Config) || type == typeof(SIP008Server) ||
         type == typeof(SingBoxConfig) || type == typeof(SingBoxOutboundConfig) ||
         type == typeof(SingBoxMultiplexConfig) ? snakeCase : camelCase).GetDataContractForType(type);
}
