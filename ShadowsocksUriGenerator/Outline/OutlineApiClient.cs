using System.Net.Security;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Outline;

/// <summary>HTTP client for the Outline server management API.</summary>
public sealed class OutlineApiClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Uri _serverInfoUri;
    private readonly Uri _serverNameUri;
    private readonly Uri _serverHostnameUri;
    private readonly Uri _serverMetricsUri;
    private readonly Uri _accessKeysUri;
    private readonly Uri _accessKeysPortUri;
    private readonly Uri _accessKeysSlashUri;
    private readonly Uri _dataUsageUri;
    private readonly Uri _dataLimitUri;
    private readonly bool _disposeHttpClient;

    /// <summary>
    /// Creates an Outline API client for the specified API key.
    /// </summary>
    /// <param name="httpClient">
    /// Generic HTTP client to use when the API key does not pin a certificate fingerprint.
    /// This <see cref="HttpClient"/> instance is ignored when the API key pins a certificate fingerprint with <see cref="OutlineApiKey.CertSha256"/>.
    /// Remember to set a timeout on the instance before passing it to this method. A 30s timeout is recommended.
    /// </param>
    /// <param name="apiKey">Outline API key.</param>
    public OutlineApiClient(HttpClient httpClient, OutlineApiKey apiKey)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(apiKey);
        if (string.IsNullOrEmpty(apiKey.CertSha256))
        {
            _httpClient = httpClient;
        }
        else
        {
            SslClientAuthenticationOptions sslClientAuthenticationOptions = new()
            {
                RemoteCertificateValidationCallback = (sender, certificate, chain, sslPolicyErrors) =>
                {
                    string? sha256Fingerprint = certificate?.GetCertHashString(HashAlgorithmName.SHA256);
                    return string.Equals(apiKey.CertSha256, sha256Fingerprint, StringComparison.OrdinalIgnoreCase);
                },
            };
            SocketsHttpHandler socketsHttpHandler = new()
            {
                SslOptions = sslClientAuthenticationOptions,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            _httpClient = new(socketsHttpHandler)
            {
                Timeout = httpClient.Timeout,
            };
            _disposeHttpClient = true;
        }

        Uri baseUri = apiKey.ApiUrl.AbsolutePath.EndsWith('/') ? apiKey.ApiUrl : new(apiKey.ApiUrl.AbsoluteUri + "/");
        _serverInfoUri = new(baseUri, "server");
        _serverNameUri = new(baseUri, "name");
        _serverHostnameUri = new(baseUri, "server/hostname-for-access-keys");
        _serverMetricsUri = new(baseUri, "metrics/enabled");
        _accessKeysUri = new(baseUri, "access-keys");
        _accessKeysPortUri = new(baseUri, "server/port-for-new-access-keys");
        _accessKeysSlashUri = new(baseUri, "access-keys/");
        _dataUsageUri = new(baseUri, "metrics/transfer");
        _dataLimitUri = new(baseUri, "server/access-key-data-limit");
    }

    /// <inheritdoc cref="HttpClient.Timeout"/>
    public TimeSpan Timeout
    {
        get => _httpClient.Timeout;
        set => _httpClient.Timeout = value;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposeHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    /// <summary>Gets server metadata and configuration.</summary>
    public Task<OutlineServerInfo?> GetServerInfoAsync(CancellationToken cancellationToken = default)
        => _httpClient.GetFromJsonAsync(_serverInfoUri, OutlineJsonSerializerContext.Default.OutlineServerInfo, cancellationToken);

    /// <summary>Sets the Outline server name.</summary>
    public Task<HttpResponseMessage> SetServerNameAsync(string name, CancellationToken cancellationToken = default)
        => _httpClient.PutAsJsonAsync(_serverNameUri, new OutlineServerName(name), OutlineJsonSerializerContext.Default.OutlineServerName, cancellationToken);

    /// <summary>Sets the hostname used for access keys.</summary>
    public Task<HttpResponseMessage> SetServerHostnameAsync(string hostname, CancellationToken cancellationToken = default)
        => _httpClient.PutAsJsonAsync(_serverHostnameUri, new OutlineServerHostname(hostname), OutlineJsonSerializerContext.Default.OutlineServerHostname, cancellationToken);

    /// <summary>Enables or disables anonymous metrics sharing on the server.</summary>
    public Task<HttpResponseMessage> SetServerMetricsAsync(bool enabled, CancellationToken cancellationToken = default)
        => _httpClient.PutAsJsonAsync(_serverMetricsUri, new OutlineMetrics(enabled), OutlineJsonSerializerContext.Default.OutlineMetrics, cancellationToken);

    /// <summary>Gets all access keys on the server.</summary>
    public Task<OutlineAccessKeysResponse?> GetAccessKeysAsync(CancellationToken cancellationToken = default)
        => _httpClient.GetFromJsonAsync(_accessKeysUri, OutlineJsonSerializerContext.Default.OutlineAccessKeysResponse, cancellationToken);

    /// <summary>Creates a new access key on the server.</summary>
    public Task<HttpResponseMessage> CreateAccessKeyAsync(CancellationToken cancellationToken = default)
        => _httpClient.PostAsync(_accessKeysUri, new StringContent(string.Empty), cancellationToken);

    /// <summary>Sets the default port for newly created access keys.</summary>
    public Task<HttpResponseMessage> SetAccessKeysPortAsync(int port, CancellationToken cancellationToken = default)
        => _httpClient.PutAsJsonAsync(_accessKeysPortUri, new OutlineAccessKeysPort(port), OutlineJsonSerializerContext.Default.OutlineAccessKeysPort, cancellationToken);

    /// <summary>Deletes an access key by ID.</summary>
    public Task<HttpResponseMessage> DeleteAccessKeyAsync(string id, CancellationToken cancellationToken = default)
        => _httpClient.DeleteAsync(new Uri(_accessKeysSlashUri, id), cancellationToken);

    /// <summary>Renames an access key by ID.</summary>
    public Task<HttpResponseMessage> SetAccessKeyNameAsync(string id, string name, CancellationToken cancellationToken = default)
        => _httpClient.PutAsJsonAsync(new Uri(_accessKeysSlashUri, $"{id}/name"), new OutlineServerName(name), OutlineJsonSerializerContext.Default.OutlineServerName, cancellationToken);

    /// <summary>Sets a data limit in bytes on an access key.</summary>
    public Task<HttpResponseMessage> SetAccessKeyDataLimitAsync(string id, long dataLimit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(dataLimit);
        return _httpClient.PutAsJsonAsync(new Uri(_accessKeysSlashUri, $"{id}/data-limit"), new OutlineDataLimitRequest(new(dataLimit)), OutlineJsonSerializerContext.Default.OutlineDataLimitRequest, cancellationToken);
    }

    /// <summary>Removes the data limit from an access key.</summary>
    public Task<HttpResponseMessage> DeleteAccessKeyDataLimitAsync(string id, CancellationToken cancellationToken = default)
        => _httpClient.DeleteAsync(new Uri(_accessKeysSlashUri, $"{id}/data-limit"), cancellationToken);

    /// <summary>Gets data usage statistics for all access keys.</summary>
    public Task<OutlineDataUsage?> GetDataUsageAsync(CancellationToken cancellationToken = default)
        => _httpClient.GetFromJsonAsync(_dataUsageUri, OutlineJsonSerializerContext.Default.OutlineDataUsage, cancellationToken);

    /// <summary>Sets the default data limit in bytes for all access keys.</summary>
    public Task<HttpResponseMessage> SetDataLimitAsync(long dataLimit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(dataLimit);
        return _httpClient.PutAsJsonAsync(_dataLimitUri, new OutlineDataLimitRequest(new(dataLimit)), OutlineJsonSerializerContext.Default.OutlineDataLimitRequest, cancellationToken);
    }

    /// <summary>Removes the default data limit for all access keys.</summary>
    public Task<HttpResponseMessage> DeleteDataLimitAsync(CancellationToken cancellationToken = default)
        => _httpClient.DeleteAsync(_dataLimitUri, cancellationToken);
}
