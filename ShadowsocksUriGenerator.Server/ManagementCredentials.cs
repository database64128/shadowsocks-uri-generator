using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace ShadowsocksUriGenerator.Server;

public sealed record OriginalTransport(bool IsHttps, IPAddress? RemoteAddress);

public sealed class ManagementCredentials
{
    private readonly List<(byte[] Hash, string UserId)> _entries = [];
    private readonly HashSet<IPAddress> _trustedProxies = [];

    public ManagementCredentials(IConfigurationSection section)
    {
        foreach (var child in section.GetSection("Tokens").GetChildren())
        {
            byte[] hash;
            try
            {
                hash = Convert.FromHexString(child.Key);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException("Management token hashes must be SHA-256 values in hexadecimal.", ex);
            }
            if (hash.Length != 32 || string.IsNullOrWhiteSpace(child.Value))
                throw new InvalidOperationException("Management token entries require a SHA-256 hash and a user ID.");
            if (_entries.Any(entry => CryptographicOperations.FixedTimeEquals(entry.Hash, hash)))
                throw new InvalidOperationException("Duplicate management token hash.");
            _entries.Add((hash, child.Value.Trim()));
        }
        if (_entries.Count == 0)
            throw new InvalidOperationException("Management requires at least one configured token hash.");
        foreach (var proxy in section.GetSection("TrustedProxies").GetChildren())
        {
            if (!IPAddress.TryParse(proxy.Value, out var address))
                throw new InvalidOperationException("Management trusted proxies must be IP addresses.");
            _trustedProxies.Add(Normalize(address));
        }
    }

    public string? Authenticate(HttpContext context)
    {
        var transport = context.Features.Get<OriginalTransport>();
        if (transport is null || (!transport.IsHttps && (!context.Request.IsHttps || transport.RemoteAddress is null || !_trustedProxies.Contains(Normalize(transport.RemoteAddress)))))
            return null;
        var authorization = context.Request.Headers.Authorization;
        if (authorization.Count != 1 || authorization[0] is not string header || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        var token = header[7..];
        if (token.Length != 43 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            return null;
        byte[] raw;
        try
        {
            raw = WebEncoders.Base64UrlDecode(token);
        }
        catch (FormatException)
        {
            return null;
        }
        if (raw.Length != 32 || WebEncoders.Base64UrlEncode(raw) != token)
            return null;
        var hash = SHA256.HashData(raw);
        string? userId = null;
        foreach (var entry in _entries)
            if (CryptographicOperations.FixedTimeEquals(entry.Hash, hash))
                userId = entry.UserId;
        return userId;
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
