using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Threading.Channels;
using Telegram.Bot.Types;

namespace ShadowsocksUriGenerator.Server;

internal sealed class TelegramWebhookEndpoint(WebhookAuthentication authentication, ChannelWriter<Update> writer, ILogger logger)
{
    public async Task<IResult> HandleAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (!authentication.IsAuthenticated(context.Request))
        {
            logger.LogWarning("Rejected unauthenticated Telegram webhook request from {RemoteAddress}.", context.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }
        if (!context.Request.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        var jsonOptions = context.RequestServices.GetRequiredService<IOptions<TelegramWebhookJsonOptions>>().Value;
        Update? update;
        try
        {
            update = await context.Request.ReadFromJsonAsync<Update>(jsonOptions.SerializerOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Results.BadRequest();
        }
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
