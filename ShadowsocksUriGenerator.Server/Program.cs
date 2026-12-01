using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.OpenApi;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Server.Controllers;
using ShadowsocksUriGenerator.Server.Utils;
using ShadowsocksUriGenerator.Services;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using Telegram.Bot.Types;

var builder = WebApplication.CreateBuilder(args);

bool scheduledTasksEnabled = builder.Configuration.GetValue<bool>("ScheduledTasks:Enabled");
bool managementEnabled = builder.Configuration.GetValue<bool>("Management:Enabled");
var managementCredentials = managementEnabled ? new ManagementCredentials(builder.Configuration.GetSection("Management")) : null;
builder.Services.AddHttpClient();
builder.Services.AddEndpointsApiExplorer();
builder.Services.Configure<JsonOptions>(options =>
{
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault;
    options.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
    options.SerializerOptions.IgnoreReadOnlyProperties = true;
});

TelegramBotWebhookOptions botWebhookOptions = new();
var botWebhookSection = builder.Configuration.GetSection(TelegramBotWebhookOptions.SectionName);
botWebhookSection.Bind(botWebhookOptions);
bool enableBotWebhook = !string.IsNullOrEmpty(botWebhookOptions.Url);
var webhookAuthentication = enableBotWebhook ? new WebhookAuthentication(botWebhookOptions.SecretToken) : null;

var sqliteStore = await ApplicationDatabase.OpenAsync(Environment.CurrentDirectory);
builder.Services.AddSingleton(sqliteStore);
if (scheduledTasksEnabled)
    builder.Services.AddHostedService<SqliteScheduledTaskService>();

if (enableBotWebhook)
{
    builder.Services.Configure<TelegramBotWebhookOptions>(botWebhookSection);
    builder.Services.ConfigureTelegramBot<JsonOptions>(opt => opt.SerializerOptions);
    builder.Services.AddSingleton<TelegramBotWebhookService>();
    builder.Services.AddHostedService(p => p.GetRequiredService<TelegramBotWebhookService>());
}

builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Shadowsocks URI Generator API Server",
        Description = "Shadowsocks URI Generator API Specifications",
        Version = "v1",
    });
    c.SchemaFilter<SnakeCaseSchemaFilter>();
    if (managementEnabled)
    {
        c.AddSecurityDefinition("ManagementBearer", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            Description = "Owner-management token; distinct from the user ID and delivery links.",
        });
        c.DocumentFilter<ManagementSecurityDocumentFilter>();
    }

    var xmlPath = $"{AppContext.BaseDirectory}{Path.GetFileNameWithoutExtension(Environment.GetCommandLineArgs()[0])}.xml";

    if (File.Exists(xmlPath))
    {
        c.IncludeXmlComments(xmlPath);
    }
    else
    {
        Console.WriteLine("Warning: XML comment file not found.");
    }
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.All;
    options.ForwardLimit = null;
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();
});

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI();

app.UseReDoc();

if (managementEnabled)
{
    app.Use(async (context, next) =>
    {
        context.Features.Set(new OriginalTransport(context.Request.IsHttps, context.Connection.RemoteIpAddress));
        await next(context);
    });
}
app.UseForwardedHeaders();
app.UseRouting();
app.Use(async (context, next) =>
{
    var started = Stopwatch.GetTimestamp();
    var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
    if (route is null)
        route = "<unmatched>";
    else if (enableBotWebhook && string.Equals(route, botWebhookOptions.RoutePattern, StringComparison.OrdinalIgnoreCase))
        route = "<telegram-webhook>";
    var status = StatusCodes.Status500InternalServerError;
    try
    {
        await next(context);
        status = context.Response.StatusCode;
    }
    finally
    {
        app.Logger.LogInformation("HTTP {Method} {Route} returned {StatusCode} in {ElapsedMs} ms.", context.Request.Method, route, status, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }
});

var ooc = ActivatorUtilities.CreateInstance<OOCv1Controller>(app.Services);
var sip008 = ActivatorUtilities.CreateInstance<SIP008Controller>(app.Services);
var shadowsocksGo = ActivatorUtilities.CreateInstance<ShadowsocksGoClientConfigController>(app.Services);
var singBox = ActivatorUtilities.CreateInstance<SingBoxOutboundConfigController>(app.Services);
app.MapGet("/ooc/v1/{id}", ooc.GetByUserId).AddEndpointFilter<SnapshotEndpointFilter>().WithTags("OOCv1").Produces<OOCv1ShadowsocksConfig>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain");
app.MapGet("/sip008/{id}", sip008.GetByUserId).AddEndpointFilter<SnapshotEndpointFilter>().WithTags("SIP008").Produces<SIP008Config>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain");
app.MapGet("/shadowsocks-go/clients/{id}", shadowsocksGo.GetByUserId).AddEndpointFilter<SnapshotEndpointFilter>().WithTags("ShadowsocksGoClientConfig").Produces<ShadowsocksGoConfig>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain");
app.MapGet("/sing-box/outbounds/{id}", singBox.GetByUserId).AddEndpointFilter<SnapshotEndpointFilter>().WithTags("SingBoxOutboundConfig").Produces<SingBoxConfig>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain");

if (managementCredentials is not null)
{
    var owned = new OwnedResourceEndpoints(sqliteStore, managementCredentials, app.Services.GetRequiredService<ILogger<OwnedResourceEndpoints>>());
    var management = app.MapGroup("/manage/v1").WithTags("Owner management")
        .WithDescription("Requires HTTPS and an administrator-provisioned management bearer token. Delivery user IDs are not management credentials.");
    management.MapGet("/groups", owned.ListGroups).AddEndpointFilter<SnapshotEndpointFilter>().WithSummary("List groups owned by the authenticated user").Produces<string[]>().Produces(401);
    management.MapPost("/groups/{group}", owned.CreateGroup).WithSummary("Create an owned group").Produces(204).Produces(400).Produces(401).Produces(409);
    management.MapPatch("/groups/{group}", owned.RenameGroup).WithSummary("Rename an owned group").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
    management.MapDelete("/groups/{group}", owned.DeleteGroup).WithSummary("Delete an owned group").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
    management.MapGet("/nodes", owned.ListNodes).AddEndpointFilter<SnapshotEndpointFilter>().WithSummary("List nodes owned by the authenticated user").Produces<OwnedNodeView[]>().Produces(401);
    management.MapPost("/groups/{group}/nodes/{node}", owned.CreateNode).WithSummary("Create a node in an owned group").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
    management.MapPut("/groups/{group}/nodes/{node}", owned.UpdateNode).WithSummary("Update an owned node").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
    management.MapPatch("/groups/{group}/nodes/{node}", owned.RenameNode).WithSummary("Rename an owned node").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
    management.MapDelete("/groups/{group}/nodes/{node}", owned.DeleteNode).WithSummary("Delete an owned node").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409);
}

if (webhookAuthentication is not null)
{
    app.MapPost(botWebhookOptions.RoutePattern, async (HttpContext context, TelegramBotWebhookService botService, CancellationToken cancellationToken) =>
    {
        if (!webhookAuthentication.IsAuthenticated(context.Request))
        {
            app.Logger.LogWarning("Rejected unauthenticated Telegram webhook request from {RemoteAddress}.", context.Connection.RemoteIpAddress);
            return Results.Unauthorized();
        }
        var update = await context.Request.ReadFromJsonAsync<Update>(cancellationToken);
        if (update is null)
            return Results.BadRequest();
        if (!botService.UpdateWriter.TryWrite(update))
        {
            app.Logger.LogWarning("Telegram webhook queue is full or unavailable; requesting delivery retry.");
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        return Results.Ok();
    });
}

app.Run();
