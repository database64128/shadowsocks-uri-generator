using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ShadowsocksUriGenerator.Server;

namespace ShadowsocksUriGenerator.Tests;

public class DatabaseBusyMiddlewareTests
{
    [Test]
    public async Task MapsBusyAndLockedButPropagatesOtherSqliteErrors()
    {
        foreach (var code in new[] { 5, 6 })
        {
            var context = new DefaultHttpContext();
            var middleware = new DatabaseBusyMiddleware(_ => throw new SqliteException("busy", code), NullLogger<DatabaseBusyMiddleware>.Instance);
            await middleware.InvokeAsync(context);
            await Assert.That(context.Response.StatusCode).IsEqualTo(503);
            await Assert.That(context.Response.Headers.RetryAfter.ToString()).IsEqualTo("30");
            await Assert.That(context.Response.Headers.CacheControl.ToString()).IsEqualTo("no-store");
        }
        var wrapped = new DatabaseBusyMiddleware(
            _ => throw new InvalidOperationException("wrapped", new SqliteException("busy", 5)),
            NullLogger<DatabaseBusyMiddleware>.Instance);
        var wrappedContext = new DefaultHttpContext();
        await wrapped.InvokeAsync(wrappedContext);
        await Assert.That(wrappedContext.Response.StatusCode).IsEqualTo(503);
        var other = new DatabaseBusyMiddleware(_ => throw new SqliteException("corrupt", 11), NullLogger<DatabaseBusyMiddleware>.Instance);
        await Assert.That(() => other.InvokeAsync(new DefaultHttpContext())).Throws<SqliteException>();
    }
}
