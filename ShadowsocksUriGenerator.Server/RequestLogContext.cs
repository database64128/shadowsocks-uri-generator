namespace ShadowsocksUriGenerator.Server;

/// <summary>Identifies the authenticated or resolved user associated with the current HTTP request.</summary>
internal sealed record RequestActor(int UserId, string UserName);

/// <summary>Stores per-request user identity and formats redacted request paths for structured logging.</summary>
internal static class RequestLogContext
{
    public static void SetActor(HttpContext context, int userId, string userName) =>
        context.Features.Set(new RequestActor(userId, userName));

    public static RequestActor? GetActor(HttpContext context) =>
        context.Features.Get<RequestActor>();

    public static string FormatSafePath(HttpContext context, bool enableBotWebhook, string webhookRoutePattern)
    {
        var rawPattern = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        if (rawPattern is null)
        {
            // Never echo unmatched raw paths: a mistyped delivery URL may carry a user's delivery secret.
            return "<unmatched>";
        }

        if (enableBotWebhook && string.Equals(rawPattern, webhookRoutePattern, StringComparison.OrdinalIgnoreCase))
            return "<telegram-webhook>";

        return rawPattern switch
        {
            "/ooc/v1/{id}" => "/ooc/v1/<redacted>",
            "/sip008/{id}" => "/sip008/<redacted>",
            "/shadowsocks-go/clients/{id}" => "/shadowsocks-go/clients/<redacted>",
            "/sing-box/outbounds/{id}" => "/sing-box/outbounds/<redacted>",
            _ => context.Request.Path.HasValue ? context.Request.Path.Value! : rawPattern,
        };
    }
}
