using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Configures connectivity probing.</summary>
internal sealed class ProbingOptions
{
    public const string SectionName = "Probing";

    public int MaxProbesPerUser { get; set; } = 10;

    /// <summary>Gets or sets how many days completed runs are kept. 0 keeps them forever.</summary>
    public int RetentionDays { get; set; } = 90;

    public void Validate()
    {
        if (RetentionDays is < 0 or > ProbeRunDatabase.MaxRetentionDays)
            throw new InvalidOperationException($"Probing:RetentionDays must be between 0 and {ProbeRunDatabase.MaxRetentionDays}.");
        if (MaxProbesPerUser <= 0)
            throw new InvalidOperationException("Probing:MaxProbesPerUser must be greater than zero.");
    }
}
