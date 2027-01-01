namespace ShadowsocksUriGenerator.Server;

/// <summary>Mounts the server under a required path prefix and rejects requests outside it.</summary>
internal sealed class ServerPathBase
{
    public const string ConfigurationKey = "PathBase";

    private ServerPathBase(PathString prefix) => Prefix = prefix;

    public PathString Prefix { get; }

    /// <summary>Loads and validates the configured path prefix, or returns null when none is configured.</summary>
    public static ServerPathBase? Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(ConfigurationKey);
        if (section.GetChildren().Any())
            throw new InvalidOperationException($"{ConfigurationKey} must be a single path.");
        if (string.IsNullOrEmpty(section.Value))
            return null;
        return new(Parse(section.Value));
    }

    /// <summary>Strips the configured prefix into <see cref="HttpRequest.PathBase"/> and rejects other requests with 404.</summary>
    public void Use(IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (!context.Request.Path.StartsWithSegments(Prefix, StringComparison.Ordinal, out var remaining))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var originalPath = context.Request.Path;
        var originalPathBase = context.Request.PathBase;
        context.Request.PathBase = originalPathBase.Add(Prefix);
        context.Request.Path = remaining;
        try
        {
            await next(context);
        }
        finally
        {
            context.Request.Path = originalPath;
            context.Request.PathBase = originalPathBase;
        }
    });

    internal static PathString Parse(string value)
    {
        if (!value.StartsWith('/'))
            throw new InvalidOperationException($"{ConfigurationKey} must start with '/'.");

        string normalized = value.Length > 1 && value.EndsWith('/') ? value[..^1] : value;
        if (normalized.Length == 1)
            throw new InvalidOperationException($"{ConfigurationKey} must be empty or contain at least one path segment.");

        ReadOnlySpan<char> remaining = normalized.AsSpan(1);
        foreach (char c in remaining)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '?' or '#' or '\\' or '%')
                throw new InvalidOperationException($"{ConfigurationKey} contains an unsupported character.");
        }

        while (true)
        {
            int slash = remaining.IndexOf('/');
            var segment = slash < 0 ? remaining : remaining.Slice(0, slash);
            if (segment.IsEmpty)
                throw new InvalidOperationException($"{ConfigurationKey} must not contain empty segments.");
            if (segment is "." or "..")
                throw new InvalidOperationException($"{ConfigurationKey} must not contain '.' or '..' segments.");
            if (slash < 0)
                break;
            remaining = remaining.Slice(slash + 1);
        }

        return new(normalized);
    }
}
