using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;
using System.Collections.Concurrent;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

/// <summary>What a stub server does with one request.</summary>
public enum StubAction
{
    /// <summary>Handles the request normally.</summary>
    Respond,

    /// <summary>Answers with HTTP 500 and changes nothing.</summary>
    Fail,

    /// <summary>Never answers, until the client gives up.</summary>
    Hang,
}

/// <summary>A loopback management API that records its requests and can fail or suspend selected ones.</summary>
internal abstract class RemoteServerStub : IAsyncDisposable
{
    private readonly WebApplication app;

    protected RemoteServerStub()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        app = builder.Build();
        app.Run(HandleAsync);
    }

    public string BaseUrl { get; private set; } = "";

    /// <summary>Gets the requests received so far, such as <c>DELETE /access-keys/1</c>.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>Gets or sets the choice made for each request line and body.</summary>
    public Func<string, string, StubAction> OnRequest { get; set; } = (_, _) => StubAction.Respond;

    public ValueTask DisposeAsync() => app.DisposeAsync();

    protected async Task ListenAsync()
    {
        await app.StartAsync();
        BaseUrl = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single();
    }

    /// <summary>Handles one request and returns the status code with an optional JSON payload.</summary>
    protected abstract (int StatusCode, object? Payload) Respond(string request, string body);

    private async Task HandleAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        string body = await reader.ReadToEndAsync(context.RequestAborted);
        string request = $"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}";
        Requests.Enqueue(request);
        switch (OnRequest(request, body))
        {
            case StubAction.Fail:
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsync("simulated failure");
                return;
            case StubAction.Hang:
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
                return;
        }
        var (statusCode, payload) = Respond(request, body);
        context.Response.StatusCode = statusCode;
        if (payload is not null)
            await context.Response.WriteAsJsonAsync(payload, JsonSerializerOptions.Web);
    }
}

/// <summary>An Outline server. New keys get increasing IDs and the password <c>pw-&lt;id&gt;</c>.</summary>
internal sealed class OutlineStub : RemoteServerStub
{
    private int nextId = 1;

    public List<OutlineAccessKey> Keys { get; } = [];
    public Dictionary<int, long> Usage { get; } = [];
    public string ApiKey => JsonSerializer.Serialize(new { apiUrl = BaseUrl });

    public static async Task<OutlineStub> StartAsync(params OutlineAccessKey[] keys)
    {
        var stub = new OutlineStub();
        stub.Keys.AddRange(keys);
        stub.nextId = keys.Select(x => int.Parse(x.Id)).DefaultIfEmpty().Max() + 1;
        await stub.ListenAsync();
        return stub;
    }

    public static OutlineAccessKey Key(string id, string name) => new()
    {
        Id = id,
        Name = name,
        Password = $"pw-{id}",
        Port = 8388,
        Method = "chacha20-ietf-poly1305",
        AccessUrl = $"ss://{id}",
    };

    protected override (int StatusCode, object? Payload) Respond(string request, string body)
    {
        switch (request)
        {
            case "GET /server":
                return (StatusCodes.Status200OK, new
                {
                    name = "outline-node",
                    serverId = "0194b1d2-0000-7000-8000-000000000099",
                    metricsEnabled = true,
                    createdTimestampMs = 1700000000000L,
                    version = "1.9.0",
                    portForNewAccessKeys = 8388,
                    hostnameForAccessKeys = "outline.example.test",
                });
            case "GET /access-keys":
                return (StatusCodes.Status200OK, new { accessKeys = Keys });
            case "GET /metrics/transfer":
                return (StatusCodes.Status200OK, new { bytesTransferredByUserId = Usage });
            case "POST /access-keys":
                var created = Key($"{nextId++}", "");
                Keys.Add(created);
                return (StatusCodes.Status201Created, created);
            case "PUT /server/access-key-data-limit" or "DELETE /server/access-key-data-limit":
                return (StatusCodes.Status204NoContent, null);
        }

        string[] parts = request.Split(' ', '/');
        if (parts is not [var method, "", "access-keys", var id, .. var rest] || Keys.Find(x => x.Id == id) is not { } key)
            return (StatusCodes.Status404NotFound, null);
        switch (method, rest)
        {
            case ("DELETE", []):
                Keys.Remove(key);
                break;
            case ("PUT", ["name"]):
                using (var document = JsonDocument.Parse(body))
                    key.Name = document.RootElement.GetProperty("name").GetString()!;
                break;
            case ("PUT", ["data-limit"]):
                using (var document = JsonDocument.Parse(body))
                    key.DataLimit = new(document.RootElement.GetProperty("limit").GetProperty("bytes").GetInt64());
                break;
            case ("DELETE", ["data-limit"]):
                key.DataLimit = null;
                break;
            default:
                return (StatusCodes.Status405MethodNotAllowed, null);
        }
        return (StatusCodes.Status204NoContent, null);
    }
}

/// <summary>An SSMv1 server under <c>/ssm</c>. Reading the stats clears them.</summary>
internal sealed class SsmStub : RemoteServerStub
{
    public Dictionary<string, string> Users { get; } = new(StringComparer.Ordinal);
    public List<SSMv1UserStats> Stats { get; } = [];
    public Uri BaseUri => new($"{BaseUrl}/ssm");

    public static async Task<SsmStub> StartAsync()
    {
        var stub = new SsmStub();
        await stub.ListenAsync();
        return stub;
    }

    public void AddStats(string username, long downlinkBytes, long uplinkBytes) =>
        Stats.Add(new() { Username = username, DownlinkPackets = 1, DownlinkBytes = downlinkBytes, UplinkPackets = 1, UplinkBytes = uplinkBytes });

    protected override (int StatusCode, object? Payload) Respond(string request, string body)
    {
        switch (request)
        {
            case "GET /ssm":
                return (StatusCodes.Status200OK, new { server = "ss-rust", apiVersion = "v1" });
            case "GET /ssm/users":
                return (StatusCodes.Status200OK, new { users = Users.Select(x => new { username = x.Key, uPSK = x.Value }) });
            case "GET /ssm/stats?clear=true":
                var stats = Stats.ToArray();
                Stats.Clear();
                return (StatusCodes.Status200OK, new
                {
                    downlinkPackets = stats.Sum(x => x.DownlinkPackets),
                    downlinkBytes = stats.Sum(x => x.DownlinkBytes),
                    uplinkPackets = stats.Sum(x => x.UplinkPackets),
                    uplinkBytes = stats.Sum(x => x.UplinkBytes),
                    tcpSessions = 0,
                    udpSessions = 0,
                    users = stats,
                });
            case "POST /ssm/users":
                using (var document = JsonDocument.Parse(body))
                    Users.Add(document.RootElement.GetProperty("username").GetString()!, document.RootElement.GetProperty("uPSK").GetString()!);
                return (StatusCodes.Status201Created, null);
        }

        string[] parts = request.Split(' ', '/');
        if (parts is not [var method, "", "ssm", "users", var escapedName] || !Users.ContainsKey(Uri.UnescapeDataString(escapedName)))
            return (StatusCodes.Status404NotFound, null);
        string name = Uri.UnescapeDataString(escapedName);
        switch (method)
        {
            case "PATCH":
                using (var document = JsonDocument.Parse(body))
                    Users[name] = document.RootElement.GetProperty("uPSK").GetString()!;
                break;
            case "DELETE":
                Users.Remove(name);
                break;
            default:
                return (StatusCodes.Status405MethodNotAllowed, null);
        }
        return (StatusCodes.Status204NoContent, null);
    }
}
