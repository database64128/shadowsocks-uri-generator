namespace ShadowsocksUriGenerator.Server;

/// <summary>Configures the server's background pull-and-deploy scheduler.</summary>
internal sealed class ScheduledTasksOptions
{
    public const string SectionName = "ScheduledTasks";

    public bool Enabled { get; set; }
    public int IntervalSecs { get; set; } = 900;
    public bool PullFromServers { get; set; } = true;
    public bool DeployToServers { get; set; }

    public void Validate()
    {
        if (Enabled && IntervalSecs <= 0)
            throw new InvalidOperationException("ScheduledTasks:IntervalSecs must be greater than zero when ScheduledTasks:Enabled is true.");
    }
}
