using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace ShadowsocksUriGenerator.Server.Utils;

/// <summary>Adds precise descriptions to management path and query parameters.</summary>
public sealed class ManagementParameterOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        string? path = context.ApiDescription.RelativePath;
        if (path is null || !path.StartsWith("manage/v1", StringComparison.Ordinal))
            return;
        foreach (var parameter in operation.Parameters ?? [])
        {
            parameter.Description = parameter.Name switch
            {
                "groupId" => "Stable numeric group ID returned by POST /manage/v1/groups or GET /manage/v1/groups.",
                "nodeId" => "Node UUIDv7 returned by POST /manage/v1/groups/{groupId}/nodes or GET /manage/v1/nodes.",
                "user" => "User name of the group member.",
                "from" => "Optional start of the time range. Use yyyy-MM-dd for a whole UTC day or yyyy-MM-ddTHH:mm:ss for a second-precision instant. Omit to start at the earliest stored sample.",
                "to" => "Optional end of the time range. yyyy-MM-dd includes the whole UTC day; yyyy-MM-ddTHH:mm:ss is exclusive. Omit to include samples through the latest stored sample.",
                _ => parameter.Description,
            };
        }
    }
}
