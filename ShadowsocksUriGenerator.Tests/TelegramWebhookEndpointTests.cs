using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShadowsocksUriGenerator.Server;
using System.Text;
using System.Threading.Channels;
using Telegram.Bot.Types;

namespace ShadowsocksUriGenerator.Tests;

public class TelegramWebhookEndpointTests
{
    [Test]
    public async Task ValidatesSecretParsesTelegramJsonAndRejectsFullQueue()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTelegramWebhookJsonOptions();
        using var provider = services.BuildServiceProvider();
        var secret = new string('a', 32);
        var queue = Channel.CreateBounded<Update>(1);
        var endpoint = new TelegramWebhookEndpoint(new WebhookAuthentication(secret), queue.Writer, NullLogger.Instance);
        const string payload = """{"update_id":42,"message":{"message_id":17,"date":0,"chat":{"id":1,"type":"private"},"from":{"id":1,"is_bot":false,"first_name":"Alice"},"text":"/group_create {\"group\":\"alpha\"}"}}""";

        DefaultHttpContext Request(string? token)
        {
            var context = new DefaultHttpContext { RequestServices = provider };
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
            if (token is not null)
                context.Request.Headers["X-Telegram-Bot-Api-Secret-Token"] = token;
            return context;
        }

        var missing = await endpoint.HandleAsync(Request(null), CancellationToken.None);
        await Assert.That(((IStatusCodeHttpResult)missing).StatusCode).IsEqualTo(401);
        var wrong = await endpoint.HandleAsync(Request(new string('b', 32)), CancellationToken.None);
        await Assert.That(((IStatusCodeHttpResult)wrong).StatusCode).IsEqualTo(401);
        await Assert.That(queue.Reader.TryPeek(out _)).IsFalse();
        var accepted = await endpoint.HandleAsync(Request(secret), CancellationToken.None);
        await Assert.That(((IStatusCodeHttpResult)accepted).StatusCode).IsEqualTo(200);
        var fullRequest = Request(secret);
        var full = await endpoint.HandleAsync(fullRequest, CancellationToken.None);
        await Assert.That(((IStatusCodeHttpResult)full).StatusCode).IsEqualTo(503);
        await Assert.That(fullRequest.Response.Headers.RetryAfter.ToString()).IsEqualTo("30");
        var malformedRequest = new DefaultHttpContext { RequestServices = provider };
        malformedRequest.Request.ContentType = "application/json";
        malformedRequest.Request.Headers["X-Telegram-Bot-Api-Secret-Token"] = secret;
        malformedRequest.Request.Body = new MemoryStream("{"u8.ToArray());
        var malformed = await endpoint.HandleAsync(malformedRequest, CancellationToken.None);
        await Assert.That(((IStatusCodeHttpResult)malformed).StatusCode).IsEqualTo(400);
        var update = await queue.Reader.ReadAsync();
        await Assert.That(update.Id).IsEqualTo(42);
        await Assert.That(update.Message!.Id).IsEqualTo(17);
        await Assert.That(update.Message.Text).IsEqualTo("/group_create {\"group\":\"alpha\"}");
    }
}
