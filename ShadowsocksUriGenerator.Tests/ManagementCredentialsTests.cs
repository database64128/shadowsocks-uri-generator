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
        var hash = Convert.ToHexString(SHA256.HashData(secret));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Management:Tokens:{hash}"] = "owner",
            ["Management:TrustedProxies:0"] = "127.0.0.1",
        }).Build();
        var credentials = new ManagementCredentials(config.GetSection("Management"));
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Headers.Authorization = $"Bearer {token}";
        context.Features.Set(new OriginalTransport(false, IPAddress.Parse("192.0.2.1")));
        await Assert.That(credentials.Authenticate(context)).IsNull();
        context.Features.Set(new OriginalTransport(false, IPAddress.IPv6Loopback));
        await Assert.That(credentials.Authenticate(context)).IsNull();
        context.Features.Set(new OriginalTransport(false, IPAddress.Loopback.MapToIPv6()));
        await Assert.That(credentials.Authenticate(context)).IsEqualTo("owner");
        context.Request.Scheme = "http";
        await Assert.That(credentials.Authenticate(context)).IsNull();
        context.Features.Set(new OriginalTransport(true, IPAddress.Parse("192.0.2.1")));
        await Assert.That(credentials.Authenticate(context)).IsEqualTo("owner");
    }

    [Test]
    public async Task InvalidConfigurationIsRejected()
    {
        var empty = new ConfigurationBuilder().Build();
        await Assert.That(() => new ManagementCredentials(empty.GetSection("Management"))).Throws<InvalidOperationException>();
        var invalid = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Management:Tokens:NOTHEX"] = "owner",
        }).Build();
        await Assert.That(() => new ManagementCredentials(invalid.GetSection("Management"))).Throws<InvalidOperationException>();
        var badProxy = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Management:Tokens:{new string('A', 64)}"] = "owner",
            ["Management:TrustedProxies:0"] = "not-an-address",
        }).Build();
        await Assert.That(() => new ManagementCredentials(badProxy.GetSection("Management"))).Throws<InvalidOperationException>();
    }
}
