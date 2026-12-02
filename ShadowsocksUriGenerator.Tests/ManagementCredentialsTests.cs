using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using ShadowsocksUriGenerator.Server;

namespace ShadowsocksUriGenerator.Tests;

public class ManagementCredentialsTests
{
    [Test]
    public async Task ForwardedHttpsRequiresExplicitlyTrustedSocketPeer()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        var token = WebEncoders.Base64UrlEncode(secret);
        var hash = Convert.ToHexStringLower(SHA256.HashData(secret));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Management:TrustedProxies:0"] = "127.0.0.1",
        }).Build();
        var credentials = new ManagementCredentials(config.GetSection("Management"));
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Headers.Authorization = $"Bearer {token}";
        await Assert.That(credentials.IsSecure(context)).IsFalse();
        context.Features.Set(new OriginalTransport(false, IPAddress.Parse("192.0.2.1")));
        await Assert.That(credentials.IsSecure(context)).IsFalse();
        await Assert.That(credentials.GetTokenHash(context)).IsNull();
        context.Features.Set(new OriginalTransport(false, IPAddress.IPv6Loopback));
        await Assert.That(credentials.GetTokenHash(context)).IsNull();
        context.Features.Set(new OriginalTransport(false, IPAddress.Loopback.MapToIPv6()));
        await Assert.That(credentials.IsSecure(context)).IsTrue();
        await Assert.That(credentials.GetTokenHash(context)).IsEqualTo(hash);
        context.Request.Scheme = "http";
        await Assert.That(credentials.IsSecure(context)).IsFalse();
        await Assert.That(credentials.GetTokenHash(context)).IsNull();
        context.Features.Set(new OriginalTransport(true, IPAddress.Parse("192.0.2.1")));
        await Assert.That(credentials.IsSecure(context)).IsTrue();
        await Assert.That(credentials.GetTokenHash(context)).IsEqualTo(hash);
        context.Request.Headers.Authorization = "Basic " + token;
        await Assert.That(credentials.GetTokenHash(context)).IsNull();
        context.Request.Headers.Authorization = "Bearer " + token + "=";
        await Assert.That(credentials.GetTokenHash(context)).IsNull();
    }

    [Test]
    public async Task InvalidTrustedProxyIsRejected()
    {
        var badProxy = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Management:TrustedProxies:0"] = "not-an-address",
        }).Build();
        await Assert.That(() => new ManagementCredentials(badProxy.GetSection("Management"))).Throws<InvalidOperationException>();
    }
}
