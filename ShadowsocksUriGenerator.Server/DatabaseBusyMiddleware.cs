using Microsoft.Data.Sqlite;

namespace ShadowsocksUriGenerator.Server;

public sealed class DatabaseBusyMiddleware(RequestDelegate next, ILogger<DatabaseBusyMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && !context.Response.HasStarted)
        {
            logger.LogWarning("SQLite database is busy; requesting a retry.");
            context.Response.Clear();
            context.Response.Headers.RetryAfter = "30";
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
    }
}
