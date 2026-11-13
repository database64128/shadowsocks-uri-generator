using Microsoft.AspNetCore.Http;
using ShadowsocksUriGenerator.Server;

namespace ShadowsocksUriGenerator.Tests;

public class WebhookAuthenticationTests
{
    [Test]
    public async Task RejectsMissingIncorrectAndMultipleSecrets()
    {
        var secret = new string('a', 32);
        var auth = new WebhookAuthentication(secret);
        var context = new DefaultHttpContext();
        await Assert.That(auth.IsAuthenticated(context.Request)).IsFalse();
        context.Request.Headers["X-Telegram-Bot-Api-Secret-Token"] = new string('b', 32);
        await Assert.That(auth.IsAuthenticated(context.Request)).IsFalse();
        context.Request.Headers["X-Telegram-Bot-Api-Secret-Token"] = new[] { secret, secret };
        await Assert.That(auth.IsAuthenticated(context.Request)).IsFalse();
        context.Request.Headers["X-Telegram-Bot-Api-Secret-Token"] = secret;
        await Assert.That(auth.IsAuthenticated(context.Request)).IsTrue();
    }

    [Test]
    public async Task RejectsUnsafeConfiguration()
    {
        await Assert.That(() => new WebhookAuthentication(null)).Throws<InvalidOperationException>();
        await Assert.That(() => new WebhookAuthentication("short")).Throws<InvalidOperationException>();
        await Assert.That(() => new WebhookAuthentication(new string('a', 31) + "!" )).Throws<InvalidOperationException>();
    }
}
