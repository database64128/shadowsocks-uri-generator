using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Primitives;

namespace ShadowsocksUriGenerator.Server.Utils;

/// <summary>
/// Minimal APIs have no MVC action descriptors. Supplying an explicit empty collection keeps
/// ApiExplorer from querying the MVC action descriptor provider, which logs a misleading
/// "No action descriptors found" message for applications that only use endpoint routing.
/// </summary>
public sealed class EmptyActionDescriptorCollectionProvider : IActionDescriptorCollectionProvider
{
    private static readonly ActionDescriptorCollection s_empty = new([], 0);

    public ActionDescriptorCollection ActionDescriptors => s_empty;

    public IChangeToken GetChangeToken() => new CancellationChangeToken(CancellationToken.None);
}
