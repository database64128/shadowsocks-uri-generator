using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

public sealed class SnapshotEndpointFilter(SnapshotStore store) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        using var snapshot = await store.LoadAsync(context.HttpContext.RequestAborted);
        context.HttpContext.Features.Set(snapshot);
        try
        {
            return await next(context);
        }
        finally
        {
            context.HttpContext.Features.Set<StorageSnapshot>(null);
        }
    }
}
