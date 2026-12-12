using System.Text.Json;

namespace ShadowsocksUriGenerator.SSMv1;

/// <summary>
/// API client of Shadowsocks Server Management API v1 (SSMv1).
/// </summary>
public sealed class SSMv1ApiClient
{
    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly Uri _usersUri;
    private readonly Uri _usersSlashUri;
    private readonly Uri _statsUri;
    private readonly Uri _statsClearUri;

    /// <summary>
    /// Constructs an API client.
    /// </summary>
    /// <param name="httpClient">The HTTP client instance.</param>
    /// <param name="baseUri">The API endpoint.</param>
    public SSMv1ApiClient(HttpClient httpClient, Uri baseUri)
    {
        _httpClient = httpClient;
        _baseUri = baseUri; // no trailing slash

        if (!baseUri.AbsolutePath.EndsWith('/'))
            baseUri = new(baseUri.AbsoluteUri + "/");

        _usersUri = new(baseUri, "users");
        _usersSlashUri = new(baseUri, "users/");
        _statsUri = new(baseUri, "stats");
        _statsClearUri = new(baseUri, "stats?clear=true");
    }

    /// <summary>
    /// Gets information about the server.
    /// </summary>
    /// <param name="cancellationToken">A token that may be used to cancel the operation.</param>
    /// <returns>The server information.</returns>
    public Task<SSMv1ServerInfo?> GetServerInfoAsync(CancellationToken cancellationToken = default) =>
        _httpClient.GetFromJsonAsync(_baseUri, SSMv1JsonSerializerContext.Default.SSMv1ServerInfo, cancellationToken);

    /// <summary>
    /// Gets the user list.
    /// </summary>
    /// <param name="cancellationToken">A token that may be used to cancel the operation.</param>
    /// <returns>The user list.</returns>
    public Task<SSMv1UserInfoList?> ListUsersAsync(CancellationToken cancellationToken = default) =>
        _httpClient.GetFromJsonAsync(_usersUri, SSMv1JsonSerializerContext.Default.SSMv1UserInfoList, cancellationToken);

    /// <summary>
    /// Adds the given user.
    /// </summary>
    /// <param name="user">The user to add.</param>
    /// <param name="cancellationToken">A token that may be used to cancel the operation.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task AddUserAsync(SSMv1UserInfo user, CancellationToken cancellationToken = default)
    {
        using HttpResponseMessage response = await _httpClient.PostAsJsonAsync(_usersUri, user, SSMv1JsonSerializerContext.Default.SSMv1UserInfo, cancellationToken);
        await ThrowIfNotSuccessAsync(response, cancellationToken);
    }

    /// <summary>
    /// Gets detailed information about the user.
    /// </summary>
    /// <param name="username">The username.</param>
    /// <param name="cancellationToken">A token that may be used to cancel the operation.</param>
    /// <returns>Detailed user information.</returns>
    public async Task<SSMv1UserDetails?> GetUserDetailsAsync(string username, CancellationToken cancellationToken = default)
    {
        Uri uri = GetUserUri(username);
        using HttpResponseMessage response = await _httpClient.GetAsync(uri, cancellationToken);
        await ThrowIfNotSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync(SSMv1JsonSerializerContext.Default.SSMv1UserDetails, cancellationToken);
    }

    /// <summary>
    /// Updates the user's PSK.
    /// </summary>
    /// <param name="username">The username.</param>
    /// <param name="uPSK">The new uPSK.</param>
    /// <param name="cancellationToken">A token that may be used to cancel the operation.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task UpdateUserAsync(string username, string uPSK, CancellationToken cancellationToken = default)
    {
        Uri uri = GetUserUri(username);
        SSMv1UserCred userCred = new()
        {
            UserPSK = uPSK,
        };
        using HttpResponseMessage response = await _httpClient.PatchAsJsonAsync(uri, userCred, SSMv1JsonSerializerContext.Default.SSMv1UserCred, cancellationToken);
        await ThrowIfNotSuccessAsync(response, cancellationToken);
    }

    /// <summary>
    /// Deletes the specified user.
    /// </summary>
    /// <param name="username">The username.</param>
    /// <param name="cancellationToken">A token that may be used to cancel the operation.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task DeleteUserAsync(string username, CancellationToken cancellationToken = default)
    {
        Uri uri = GetUserUri(username);
        using HttpResponseMessage response = await _httpClient.DeleteAsync(uri, cancellationToken);
        await ThrowIfNotSuccessAsync(response, cancellationToken);
    }

    private Uri GetUserUri(string username) => new(_usersSlashUri, Uri.EscapeDataString(username));

    private static async Task ThrowIfNotSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            SSMv1Error? error = null;
            try
            {
                error = await response.Content.ReadFromJsonAsync(SSMv1JsonSerializerContext.Default.SSMv1Error, cancellationToken);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
            }
            throw new SSMv1ApiException(error?.Error
                ?? $"SSMv1 request failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase ?? response.StatusCode.ToString()}).");
        }
    }

    /// <summary>
    /// Gets traffic stats.
    /// </summary>
    /// <param name="cancellationToken">A token that may be used to cancel the operation.</param>
    /// <returns>Server's traffic stats.</returns>
    public Task<SSMv1Stats?> GetStatsAsync(CancellationToken cancellationToken = default) =>
        _httpClient.GetFromJsonAsync(_statsUri, SSMv1JsonSerializerContext.Default.SSMv1Stats, cancellationToken);

    /// <summary>
    /// Gets and clears traffic stats.
    /// </summary>
    /// <param name="cancellationToken">A token that may be used to cancel the operation.</param>
    /// <returns>Server's traffic stats.</returns>
    public Task<SSMv1Stats?> GetAndClearStatsAsync(CancellationToken cancellationToken = default) =>
        _httpClient.GetFromJsonAsync(_statsClearUri, SSMv1JsonSerializerContext.Default.SSMv1Stats, cancellationToken);
}
