namespace ShadowsocksUriGenerator.Server;

/// <summary>Configures connectivity probing.</summary>
internal sealed class ProbingOptions
{
    public const string SectionName = "Probing";

    public int MaxProbesPerUser { get; set; } = 10;

    public void Validate()
    {
        if (MaxProbesPerUser <= 0)
            throw new InvalidOperationException("Probing:MaxProbesPerUser must be greater than zero.");
    }
}
