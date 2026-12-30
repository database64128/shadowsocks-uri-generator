using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Data.Common;
using System.Globalization;
using System.Net;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeManagementEndpointsTests
{
    [Test]
    [Arguments("create")]
    [Arguments("update")]
    [Arguments("rotate")]
    [Arguments("delete")]
    public async Task UserReplacedAfterAuthenticationIsNotAffected(string operation)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            var (token, hash) = ManagementToken.Generate();
            await new ManagementTokenStore(fixture.Store.Options).CreateAsync("bob", "primary", hash);
            var (probeId, _) = await fixture.AddProbeAsync("bob");
            string carolHash = "";
            // Authentication has finished when the endpoint starts its write transaction.
            var replaceUser = new BeforeTransaction(async () =>
            {
                var admin = new AdminDatabase(fixture.Store.Options);
                await admin.RemoveUsersAsync(["bob"]);
                await admin.AddUsersAsync(["carol"]);
                await Assert.That((await fixture.Store.FindUserAsync("carol"))!.Id).IsEqualTo(ProbeFixture.BobId);
                (int carolProbeId, carolHash) = await fixture.AddProbeAsync("carol", "hers");
                await Assert.That(carolProbeId).IsEqualTo(probeId);
            });
            var options = new DbContextOptionsBuilder<StorageContext>(fixture.Store.Options).AddInterceptors(replaceUser).Options;
            var endpoints = new ProbeManagementEndpoints(new ProbeDatabase(options), new ProbeConnectivityDatabase(options), new OwnedResourceDatabase(options),
                new ManagementCredentials(new ConfigurationBuilder().Build().GetSection("Management")), new ProbingOptions());
            var context = new DefaultHttpContext();
            context.Request.Headers.Authorization = $"Bearer {token}";
            context.Features.Set(new OriginalTransport(true, IPAddress.Loopback));

            var result = await (operation switch
            {
                "create" => endpoints.CreateProbe(context, new CreateProbeRequest("new", null)),
                "update" => endpoints.UpdateProbe(context, probeId, new UpdateProbeRequest("stolen", 1)),
                "rotate" => endpoints.RotateToken(context, probeId),
                _ => endpoints.DeleteProbe(context, probeId),
            });

            await Assert.That(replaceUser.Ran).IsTrue();
            await Assert.That(((IStatusCodeHttpResult)result).StatusCode).IsEqualTo(StatusCodes.Status401Unauthorized);
            var probe = (await fixture.Probes.ListAsync()).Single();
            await Assert.That((probe.Name, probe.Owner, probe.DownConsecutiveFailures)).IsEqualTo(("hers", "carol", 3));
            await Assert.That(await fixture.Probes.ResolveTokenAsync(carolHash)).IsNotNull();
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    // The current second is included, because runs are stored with a precision of one second.
    [Arguments(null, null, "2026-01-01T12:00:01Z", "2026-01-02T12:00:01Z")]
    [Arguments("2026-01-02T00:00:00Z", null, "2026-01-02T00:00:00Z", "2026-01-02T12:00:01Z")]
    [Arguments(null, "2025-06-02T01:00:00+02:00", "2025-05-31T23:00:00Z", "2025-06-01T23:00:00Z")]
    // These ends are valid instants, but moving them by a day in their own offset or in UTC leaves the supported range.
    [Arguments(null, "0001-01-01T23:30:00-02:00", "0001-01-01T01:30:00Z", "0001-01-02T01:30:00Z")]
    [Arguments(null, "0001-01-01T12:00:00Z", "0001-01-01T00:00:00Z", "0001-01-01T12:00:00Z")]
    [Arguments("9999-12-31T23:59:59+14:00", null, "9999-12-31T09:59:59Z", "2026-01-02T12:00:01Z")]
    public async Task OpenHistoryRangesAreFilledInUtc(string? from, string? to, string expectedFrom, string expectedTo)
    {
        await Assert.That(TrafficRange.TryParseRange(from, to, out var range)).IsTrue();
        var filled = ProbeManagementEndpoints.FillHistoryRange(range, new DateTimeOffset(2026, 1, 2, 12, 0, 0, 999, TimeSpan.Zero));
        await Assert.That(filled).IsEqualTo(new TrafficRange(Parse(expectedFrom), Parse(expectedTo)));
        await Assert.That((filled.From!.Value.Offset, filled.ToExclusive!.Value.Offset)).IsEqualTo((TimeSpan.Zero, TimeSpan.Zero));
    }

    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    private sealed class BeforeTransaction(Func<Task> action) : DbTransactionInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (!Ran)
            {
                Ran = true;
                await action();
            }
            return result;
        }
    }
}
