namespace ShadowsocksUriGenerator.OnlineConfig;

/// <summary>
/// OOCv1 API access information.
/// Serialize and deserialize in camelCase. The protocol's UserId field contains the delivery secret, not the numeric user ID.
/// </summary>
public record OOCv1ApiToken(int Version, string BaseUrl, string Secret, string UserId, string? CertSha256);
