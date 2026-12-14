using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace ShadowsocksUriGenerator.Server.Utils;

/// <summary>Documents the management bearer scheme and applies it to owner-management operations.</summary>
internal sealed class ManagementSecurityDocumentTransformer : IOpenApiDocumentTransformer
{
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        document.Info = new OpenApiInfo
        {
            Title = "Shadowsocks URI Generator API Server",
            Description = "Shadowsocks URI Generator API Specifications",
            Version = "v1",
        };
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["ManagementBearer"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            Description = "Owner-management token; distinct from the user ID and delivery links.",
        };

        foreach (var (path, item) in document.Paths)
        {
            if (!path.StartsWith("/manage/v1/", StringComparison.Ordinal) || item.Operations is null)
                continue;
            foreach (var operation in item.Operations.Values)
                operation.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("ManagementBearer", document)] = [] }];
        }
        return Task.CompletedTask;
    }
}
