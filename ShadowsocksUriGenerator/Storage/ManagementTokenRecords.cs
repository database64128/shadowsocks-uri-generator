namespace ShadowsocksUriGenerator.Storage;

/// <summary>Stores a hashed owner-management bearer token for a user.</summary>
public sealed class ManagementTokenRecord
{
    /// <summary>Gets or sets the numeric ID of the user who owns this token.</summary>
    public int UserId { get; set; }

    /// <summary>Gets or sets the unique token name within the user's tokens.</summary>
    public string Name { get; set; } = "";

    /// <summary>Gets or sets the canonical lowercase SHA-256 hex hash of the bearer token.</summary>
    public string Hash { get; set; } = "";
}
