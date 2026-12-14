using Microsoft.Data.Sqlite;

namespace ShadowsocksUriGenerator.Server;

internal sealed class DatabaseBusyMiddleware(RequestDelegate next, ILogger<DatabaseBusyMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception ex) when (!context.Response.HasStarted && IsDatabaseBusy(ex))
        {
            logger.LogWarning(ex, "SQLite database is busy; requesting a retry.");
            context.Response.Clear();
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.RetryAfter = "30";
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
    }

    internal static bool IsDatabaseBusy(Exception exception) => exception switch
    {
        SqliteException sqlite => sqlite.SqliteErrorCode is 5 or 6,
        AggregateException aggregate => aggregate.InnerExceptions.Any(IsDatabaseBusy),
        _ => exception.InnerException is not null && IsDatabaseBusy(exception.InnerException),
    };
}
