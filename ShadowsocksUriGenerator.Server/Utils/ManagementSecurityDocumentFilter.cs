using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace ShadowsocksUriGenerator.Server.Utils;

public sealed class ManagementSecurityDocumentFilter : IDocumentFilter
{
    public void Apply(OpenApiDocument document, DocumentFilterContext context)
    {
        foreach (var (path, item) in document.Paths)
        {
            if (!path.StartsWith("/manage/v1/", StringComparison.Ordinal))
                continue;
            if (item.Operations is null)
                continue;
            foreach (var operation in item.Operations.Values)
                operation.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("ManagementBearer", document)] = [] }];
        }
    }
}
