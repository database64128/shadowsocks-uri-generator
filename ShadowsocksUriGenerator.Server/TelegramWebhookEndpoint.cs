using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Telegram.Bot.Types;

namespace ShadowsocksUriGenerator.Server;

public sealed class TelegramWebhookEndpoint(WebhookAuthentication authentication, ChannelWriter<Update> writer, ILogger logger)
{
    public async Task<IResult> HandleAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (!authentication.IsAuthenticated(context.Request))
        {
            logger.LogWarning("Rejected unauthenticated Telegram webhook request from {RemoteAddress}.", context.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }
        var jsonOptions = context.RequestServices.GetRequiredService<IOptions<TelegramWebhookJsonOptions>>().Value;
        var update = await context.Request.ReadFromJsonAsync<Update>(jsonOptions.SerializerOptions, cancellationToken);
        if (update is null)
            return Results.BadRequest();
        if (!writer.TryWrite(update))
        {
            logger.LogWarning("Telegram webhook queue is full or unavailable; requesting delivery retry.");
            context.Response.Headers.RetryAfter = "30";
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        return Results.Ok();
    }
}
