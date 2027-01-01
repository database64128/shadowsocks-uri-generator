using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Registers connectivity probing and maps its endpoints.</summary>
internal static class ProbingExtensions
{
    public static void AddProbing(this WebApplicationBuilder builder)
    {
        var options = new ProbingOptions();
        builder.Configuration.GetSection(ProbingOptions.SectionName).Bind(options);
        options.Validate();
        builder.Services.AddSingleton(options);
        builder.Services.AddHostedService<ProbeMaintenanceService>();
    }

    public static void MapProbing(this WebApplication app, ManagementCredentials managementCredentials)
    {
        var databaseOptions = app.Services.GetRequiredService<DbContextOptions<StorageContext>>();
        var probes = new ProbeDatabase(databaseOptions);

        var owned = new ProbeManagementEndpoints(probes, new ProbeConnectivityDatabase(databaseOptions),
            new OwnedResourceDatabase(databaseOptions), managementCredentials, app.Services.GetRequiredService<ProbingOptions>());
        var management = app.MapGroup("/manage/v1").WithTags("Connectivity");
        management.MapGet("/probes", (Delegate)owned.ListProbes).WithSummary("List probes owned by the authenticated user")
            .WithDescription("Requires HTTPS and a management bearer token. Tokens are never listed.").Produces<ProbeView[]>().Produces(401).Produces(503);
        management.MapPost("/probes", owned.CreateProbe).WithSummary("Create a probe")
            .WithDescription("Returns the probe token, which is shown only once. A node is down after downConsecutiveFailures failures in a row (1-100, default 3).")
            .Produces<CreatedProbeView>(201).Produces(400).Produces(401).Produces(409).Produces(503);
        management.MapPatch("/probes/{probeId}", owned.UpdateProbe).WithSummary("Rename a probe or change its failure threshold")
            .WithDescription("A new threshold takes effect immediately. After renaming a probe, update the name in the probe's configuration.")
            .Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
        management.MapPost("/probes/{probeId}/token/rotate", owned.RotateToken).WithSummary("Replace a probe token")
            .WithDescription("Invalidates the current token and returns the new one, which is shown only once.")
            .Produces<ProbeTokenView>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(503);
        management.MapDelete("/probes/{probeId}", owned.DeleteProbe).WithSummary("Delete a probe and its history")
            .WithDescription("Deletes the probe with its runs, results, and current states. Its token stops working immediately. A tag rule reference prevents deletion (409).")
            .Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces<string>(409).Produces(503);
        management.MapGet("/connectivity", owned.GetConnectivity).WithSummary("Get the current connectivity of visible nodes")
            .WithDescription("Covers nodes in public groups and in private groups that the user owns or is a member of, and nodes the user owns. "
                + "A probe reports status \"up\" with a null lastObservedAt until it has tested a node's current configuration. "
                + "A node that a probe cannot test has probeable set to false and no status.")
            .Produces<NodeConnectivityView[]>().Produces(400).Produces(401).Produces(404).Produces(503);
        management.MapGet("/nodes/{nodeId}/connectivity", owned.GetNodeConnectivity).WithSummary("Get past connectivity results of a visible node")
            .WithDescription("Returns the newest results first. To get the next page, pass nextBeforeRunId as beforeRunId.")
            .Produces<NodeConnectivityHistoryView>().Produces(400).Produces(401).Produces(404).Produces(503);

        var endpoints = new ProbeEndpoints(new ProbeRunDatabase(databaseOptions), new ProbeCredentials(managementCredentials, probes),
            app.Services.GetRequiredService<ILogger<ProbeEndpoints>>());
        var probe = app.MapGroup("/probe/v1").WithTags("Probe");
        probe.MapPost("/runs", (Delegate)endpoints.StartRun).WithSummary("Start a run and get the nodes to test")
            .WithDescription("Requires a probe bearer token, and HTTPS unless the probe connects directly from the same host. "
                + $"The response contains credentials and a tcpFastOpen flag for each target. A probe can start one run with at most {ProbeRunDatabase.MaxTargetsPerRun} nodes every 60 seconds.")
            .Accepts<ProbeRunRequest>("application/json").Produces<ProbeRunResponse>(201).Produces(400).Produces(401).Produces(409).Produces(429).Produces(503);
        probe.MapPut("/runs/{runId}/results", endpoints.CompleteRun).WithSummary("Submit the results of the newest run")
            .WithDescription("Outcomes are 0 (success), 1 (timeout), 2 (connect failed), 3 (invalid response), 4 (local error), and 5 (unsupported). "
                + "Return endpointVersion and credentialHash unchanged; entries that no longer match the server are discarded. Repeating a completed run has no effect.")
            .Accepts<ProbeResultsRequest>("application/json").Produces(204).Produces(400).Produces(401).Produces(404).Produces(409).Produces(503);
    }
}
