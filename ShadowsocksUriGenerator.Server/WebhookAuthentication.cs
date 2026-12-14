using System.Security.Cryptography;
using System.Text;

namespace ShadowsocksUriGenerator.Server;

internal sealed class WebhookAuthentication
{
    private readonly byte[] _secret;

    public WebhookAuthentication(string? secret)
    {
        if (secret is null || secret.Length is < 32 or > 256 || secret.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new InvalidOperationException("Telegram webhook requires a secret token of 32 to 256 ASCII letters, digits, underscores or hyphens.");
        _secret = Encoding.ASCII.GetBytes(secret);
    }

    public bool IsAuthenticated(HttpRequest request)
    {
        var values = request.Headers["X-Telegram-Bot-Api-Secret-Token"];
        if (values.Count != 1 || values[0] is not string value || value.Length != _secret.Length || value.Any(c => !char.IsAscii(c)))
            return false;
        return CryptographicOperations.FixedTimeEquals(_secret, Encoding.ASCII.GetBytes(value));
    }
}
