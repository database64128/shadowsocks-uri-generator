using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace ShadowsocksUriGenerator.Server.Utils;

/// <summary>Adds precise descriptions to management and probe path and query parameters.</summary>
internal sealed class ManagementParameterOperationTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        string? path = context.Description.RelativePath;
        if (path is null || !path.StartsWith("manage/v1", StringComparison.Ordinal) && !path.StartsWith("probe/v1", StringComparison.Ordinal))
            return Task.CompletedTask;
        bool isDeleteTraffic = string.Equals(context.Description.HttpMethod, HttpMethods.Delete, StringComparison.OrdinalIgnoreCase)
            && path.EndsWith("/traffic", StringComparison.Ordinal);
        bool isConnectivity = path.EndsWith("/connectivity", StringComparison.Ordinal);
        foreach (var parameter in operation.Parameters ?? [])
        {
            parameter.Description = parameter.Name switch
            {
                "groupId" => "Stable numeric group ID returned by POST /manage/v1/groups or GET /manage/v1/groups.",
                "nodeId" => "Node UUIDv7 returned by POST /manage/v1/groups/{groupId}/nodes or GET /manage/v1/nodes.",
                "user" => "User name of the group member.",
                "probeId" => "Numeric probe ID returned by POST /manage/v1/probes or GET /manage/v1/connectivity.",
                "runId" => "Numeric run ID returned by POST /probe/v1/runs.",
                "beforeRunId" => "Optional cursor. Only returns results older than this position; use nextBeforeRunId of the previous page.",
                "limit" => "Optional maximum number of results from 1 to 1000. Defaults to 200.",
                "from" when isConnectivity => "Optional start of the time range. Use yyyy-MM-dd for a whole UTC day or yyyy-MM-ddTHH:mm:ss for a second-precision instant. Omit to start 24 hours before the end.",
                "to" when isConnectivity => "Optional end of the time range. yyyy-MM-dd includes the whole UTC day; yyyy-MM-ddTHH:mm:ss is exclusive. Omit to end now.",
                "from" => isDeleteTraffic
                    ? "Required start of the time range. Use yyyy-MM-dd for a whole UTC day or yyyy-MM-ddTHH:mm:ss for a second-precision instant."
                    : "Optional start of the time range. Use yyyy-MM-dd for a whole UTC day or yyyy-MM-ddTHH:mm:ss for a second-precision instant. Omit to start at the earliest stored sample.",
                "to" => isDeleteTraffic
                    ? "Required end of the time range. yyyy-MM-dd includes the whole UTC day; yyyy-MM-ddTHH:mm:ss is exclusive."
                    : "Optional end of the time range. yyyy-MM-dd includes the whole UTC day; yyyy-MM-ddTHH:mm:ss is exclusive. Omit to include samples through the latest stored sample.",
                _ => parameter.Description,
            };
        }
        return Task.CompletedTask;
    }
}
