using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

/// <summary>
/// OOCv1 API access information.
/// Serialize and deserialize in camelCase. The protocol's UserId field contains the delivery secret, not the numeric user ID.
/// </summary>
[JsonNamingPolicy(JsonKnownNamingPolicy.CamelCase)]
public record OOCv1ApiToken(int Version, string BaseUrl, string Secret, string UserId, string? CertSha256)
{
    /// <summary>Trims trailing slashes from an API server base URL.</summary>
    public static string NormalizeBaseUrl(string? baseUrl) =>
        string.IsNullOrWhiteSpace(baseUrl) ? "" : baseUrl.Trim().TrimEnd('/');

    /// <summary>Combines a legacy base URL and secret path into a single normalized base URL.</summary>
    public static string CombineLegacyBaseUrl(string? baseUrl, string? secretPath)
    {
        string normalizedBase = NormalizeBaseUrl(baseUrl);
        if (normalizedBase.Length == 0)
            return "";
        string normalizedSecret = string.IsNullOrWhiteSpace(secretPath) ? "" : secretPath.Trim().Trim('/');
        return normalizedSecret.Length == 0 ? normalizedBase : $"{normalizedBase}/{normalizedSecret}";
    }

    /// <summary>
    /// Creates an <see cref="OOCv1ApiToken"/> from a unified API server base URL (which may include a path prefix)
    /// by splitting it into the authority and trimmed path segments expected by OOCv1 clients.
    /// </summary>
    public static OOCv1ApiToken Create(string apiServerBaseUrl, string deliverySecret, string? certSha256 = null)
    {
        string normalized = NormalizeBaseUrl(apiServerBaseUrl);
        if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            string authority = uri.GetLeftPart(UriPartial.Authority);
            string secretPath = uri.AbsolutePath.Trim('/');
            return new(1, authority, secretPath, deliverySecret, certSha256);
        }
        return new(1, normalized, "", deliverySecret, certSha256);
    }
}
