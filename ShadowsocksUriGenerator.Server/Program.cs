using Microsoft.AspNetCore.Http.Json;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Server.Utils;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;

using var consoleEncodingScope = ConsoleHelper.ConfigureUtf8OutputEncoding();
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSystemd();
// Capture the socket peer before our single trusted-proxy pass.
builder.Configuration["ForwardedHeaders_Enabled"] = "false";
// Hosting request-start logs include paths, which contain delivery bearer secrets.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
ScheduledTasksOptions scheduledTasksOptions = new();
var scheduledTasksSection = builder.Configuration.GetSection(ScheduledTasksOptions.SectionName);
scheduledTasksSection.Bind(scheduledTasksOptions);
TelegramBotWebhookOptions botWebhookOptions = new();
var botWebhookSection = builder.Configuration.GetSection(TelegramBotWebhookOptions.SectionName);
botWebhookSection.Bind(botWebhookOptions);
bool enableBotWebhook = !string.IsNullOrEmpty(botWebhookOptions.Url);

ManagementCredentials managementCredentials;
ServerPathBase? serverPathBase;
WebhookAuthentication? webhookAuthentication;
ClientCertificateAuthority? clientCertificateAuthority = null;
StorageDatabase? sqliteStore = null;
try
{
    scheduledTasksOptions.Validate();
    builder.AddProbing();
    managementCredentials = new ManagementCredentials(builder.Configuration.GetSection("Management"));
    serverPathBase = ServerPathBase.Load(builder.Configuration);
    webhookAuthentication = enableBotWebhook ? new WebhookAuthentication(botWebhookOptions.SecretToken) : null;
    if (enableBotWebhook)
        _ = BotService.ValidateBotToken(builder.Configuration[$"{BotConfig.SectionName}:{nameof(BotConfig.BotToken)}"]);
    clientCertificateAuthority = ClientCertificateAuthority.Load(builder.Configuration, builder.Environment.ContentRootPath);
    sqliteStore = await ApplicationDatabase.OpenConnectionStringAsync(
        builder.Configuration.GetConnectionString(ApplicationDatabase.ConnectionStringName),
        builder.Configuration[ApplicationDatabase.LegacyDatabasePathConfigurationKey]);
}
catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or InvalidDataException)
{
    sqliteStore?.Dispose();
    clientCertificateAuthority?.Dispose();
    Console.Error.WriteLine(ex.Message);
    Environment.ExitCode = 1;
    return;
}

if (clientCertificateAuthority is not null)
    builder.WebHost.ConfigureKestrel(options => options.ConfigureHttpsDefaults(clientCertificateAuthority.Configure));
builder.Services.AddHttpClient();
builder.Services.Configure<JsonOptions>(options =>
{
    options.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
    options.SerializerOptions.IgnoreReadOnlyProperties = true;
    // Web defaults allow reading numbers from JSON strings, which makes OpenAPI emit
    // ["integer", "string"] with a regex pattern and breaks Swagger UI validation on required numeric parameters.
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    // Generated metadata must precede ASP.NET Core's reflection fallback. These options replace the contexts' own,
    // so the online config models declare their naming policy and ignore condition themselves.
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, OnlineConfigSnakeCaseJsonSerializerContext.Default);
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, OnlineConfigCamelCaseJsonSerializerContext.Default);
});
builder.Services.AddSingleton(sqliteStore);
builder.Services.AddSingleton(sqliteStore.Options);
if (scheduledTasksOptions.Enabled)
{
    builder.Services.Configure<ScheduledTasksOptions>(scheduledTasksSection);
    builder.Services.AddHostedService<ScheduledTaskService>();
}

if (enableBotWebhook)
{
    TelegramBotWebhookService.ConfigureHttpClient(
        builder.Services.AddHttpClient(BotService.HttpClientName));
    builder.Services.Configure<BotConfig>(builder.Configuration.GetSection(BotConfig.SectionName));
    builder.Services.Configure<TelegramBotWebhookOptions>(botWebhookSection);
    builder.Services.AddTelegramWebhookJsonOptions();
    builder.Services.AddSingleton<TelegramBotWebhookService>();
    builder.Services.AddHostedService(p => p.GetRequiredService<TelegramBotWebhookService>());
}

builder.Services.AddOpenApi("v1", options =>
{
    options.AddDocumentTransformer<ManagementSecurityDocumentTransformer>();
    options.AddOperationTransformer<ManagementParameterOperationTransformer>();
});
// AddOpenApi calls AddEndpointsApiExplorer internally. Its ApiDescriptionGroupCollectionProvider
// still asks MVC for action descriptors even though this app only uses endpoint routing. An
// explicit empty collection prevents the misleading "No action descriptors found" message;
// it does not suppress any other logging.
builder.Services.AddSingleton<Microsoft.AspNetCore.Mvc.Infrastructure.IActionDescriptorCollectionProvider, EmptyActionDescriptorCollectionProvider>();

var app = builder.Build();
app.Lifetime.ApplicationStopped.Register(sqliteStore.Dispose);
if (clientCertificateAuthority is not null)
    app.Lifetime.ApplicationStopped.Register(clientCertificateAuthority.Dispose);

managementCredentials.UseTrustedProxyForwarding(app);
serverPathBase?.Use(app);
app.MapOpenApi();
app.UseSwaggerUI(options => options.SwaggerEndpoint("../openapi/v1.json", "Shadowsocks URI Generator API Server v1"));
app.UseReDoc(options => options.SpecUrl = "../openapi/v1.json");

app.UseRouting();
app.Use(async (context, next) =>
{
    // API responses can contain delivery credentials and management data.
    context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.Use(async (context, next) =>
{
    var started = Stopwatch.GetTimestamp();
    var status = StatusCodes.Status500InternalServerError;
    try
    {
        await next(context);
        status = context.Response.StatusCode;
    }
    finally
    {
        if (app.Logger.IsEnabled(LogLevel.Information))
        {
            var safePath = RequestLogContext.FormatSafePath(context, enableBotWebhook, botWebhookOptions.RoutePattern);
            var actor = RequestLogContext.GetActor(context);
            var remote = context.Connection.RemoteIpAddress;
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (actor is not null)
            {
                app.Logger.LogInformation(
                    "HTTP {Method} {Path} by {Username} (user ID {UserId}) from {RemoteAddress} returned {StatusCode} in {ElapsedMs} ms.",
                    context.Request.Method, safePath, actor.UserName, actor.UserId, remote, status, elapsedMs);
            }
            else
            {
                app.Logger.LogInformation(
                    "HTTP {Method} {Path} from {RemoteAddress} returned {StatusCode} in {ElapsedMs} ms.",
                    context.Request.Method, safePath, remote, status, elapsedMs);
            }
        }
    }
});
app.UseMiddleware<DatabaseBusyMiddleware>();

var onlineConfig = new OnlineConfigEndpoints(sqliteStore.Options, app.Services.GetRequiredService<ILogger<OnlineConfigEndpoints>>());
app.MapGet("/ooc/v1/{id}", onlineConfig.GetOOCv1).WithTags("OOCv1").Produces<OOCv1ShadowsocksConfig>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain").Produces(503);
app.MapGet("/sip008/{id}", onlineConfig.GetSIP008).WithTags("SIP008").Produces<SIP008Config>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain").Produces(503);
app.MapGet("/shadowsocks-go/clients/{id}", onlineConfig.GetShadowsocksGo).WithTags("ShadowsocksGoClientConfig").Produces<ShadowsocksGoConfig>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain").Produces(503);
app.MapGet("/sing-box/outbounds/{id}", onlineConfig.GetSingBox).WithTags("SingBoxOutboundConfig").Produces<SingBoxConfig>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain").Produces(503);

var registration = new RegistrationEndpoints(sqliteStore.Options, managementCredentials, app.Services.GetRequiredService<ILogger<RegistrationEndpoints>>());
app.MapPost("/registration/v1/users", registration.Register).WithTags("Registration")
    .WithSummary("Register a user with a single-use registration token")
    .WithDescription("Requires HTTPS. The response contains a newly generated management token shown only once.")
    .Produces<RegisteredUserResponse>().Produces(400).Produces(401).Produces(409).Produces(503);

{
    var owned = new OwnedResourceEndpoints(sqliteStore.Options, managementCredentials, app.Services.GetRequiredService<ILogger<OwnedResourceEndpoints>>());
    var management = app.MapGroup("/manage/v1").WithTags("Owner management")
        .WithDescription("Requires HTTPS and a management bearer token. User IDs and delivery secrets are not management credentials.");
    management.MapPatch("/user", owned.RenameUser).WithSummary("Rename the authenticated user")
        .WithDescription("Changes the authenticated user's username. User IDs, delivery secrets, memberships, ownership, and tokens are preserved.")
        .Produces(204).Produces(400).Produces(401).Produces(409).Produces(503);
    management.MapPost("/bot-link", registration.CreateBotLink).WithSummary("Create a single-use Telegram linking token")
        .WithDescription("Returns a token shown once and valid for one hour. Send it only to the intended Telegram bot.").Produces<IssuedBotLinkResponse>().Produces(401).Produces(503);
    management.MapGet("/delivery-secret", registration.GetDeliverySecret).WithSummary("Get the online config delivery secret")
        .WithDescription("Returns the authenticated user's current online config delivery secret.").Produces<DeliverySecretResponse>().Produces(401).Produces(503);
    management.MapPost("/delivery-secret/rotate", registration.RotateDeliverySecret).WithSummary("Replace the online config delivery secret")
        .WithDescription("Invalidates existing online config links and returns the new delivery secret.").Produces<DeliverySecretResponse>().Produces(401).Produces(503);
    management.MapGet("/groups", (Delegate)owned.ListGroups).WithSummary("List groups owned by the authenticated user").Produces<OwnedGroupView[]>().Produces(401).Produces(503);
    management.MapPost("/groups", owned.CreateGroup).WithSummary("Create an owned group").WithDescription("Creates a private group and returns its stable numeric ID. Requires a management bearer token.").Produces<CreatedGroupView>(201).Produces(400).Produces(401).Produces(409).Produces(503);
    management.MapPatch("/groups/{groupId}", owned.RenameGroup).WithSummary("Rename an owned group").WithDescription("groupId is the stable numeric group ID returned by the create or list endpoint.").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapDelete("/groups/{groupId}", owned.DeleteGroup).WithSummary("Delete an owned group").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapGet("/groups/{groupId}/ssmv1", owned.GetSsmv1Server).WithSummary("Get the SSMv1 server configuration of an owned group").Produces<Ssmv1ServerView>().Produces(401).Produces(403).Produces(404).Produces(503);
    management.MapPut("/groups/{groupId}/ssmv1", owned.SetSsmv1Server).WithSummary("Associate or update the SSMv1 server of an owned group").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapDelete("/groups/{groupId}/ssmv1", owned.RemoveSsmv1Server).WithSummary("Remove the SSMv1 server association from an owned group").Produces(204).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapGet("/groups/{groupId}/members", owned.GetGroupMembers).WithSummary("List members of an owned group").Produces<GroupMembersView>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(503);
    management.MapGet("/groups/{groupId}/traffic", owned.GetGroupTraffic).WithSummary("Query aggregated SSMv1 traffic of an owned group").WithDescription("Accepts optional from and to query values. yyyy-MM-dd selects whole UTC days with an inclusive end; yyyy-MM-ddTHH:mm:ss selects second-precision instants with an exclusive end. Returns every SSMv1 counter accumulated over the requested range, plus current Outline usage and per-user counters.").Produces<GroupTrafficView>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(503);
    management.MapDelete("/groups/{groupId}/traffic", owned.DeleteGroupTraffic).WithSummary("Delete SSMv1 traffic samples of an owned group").WithDescription("Requires from and to query values. yyyy-MM-dd selects whole UTC days with an inclusive end; yyyy-MM-ddTHH:mm:ss selects second-precision instants with an exclusive end.").Produces<TrafficDeletionView>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapPost("/groups/{groupId}/members", owned.AddGroupMembers).WithSummary("Add users to an owned private group").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapDelete("/groups/{groupId}/members/{user}", owned.RemoveGroupMember).WithSummary("Remove a user from an owned private group").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapPut("/groups/{groupId}/members/{user}/credential", owned.SetGroupMemberCredential).WithSummary("Set a member's credential in an owned group").WithDescription("Sets or replaces the member's Shadowsocks method and password. Owners of manually configured servers can use this to provision per-user credentials.").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapDelete("/groups/{groupId}/members/{user}/credential", owned.RemoveGroupMemberCredential).WithSummary("Clear a member's credential in an owned group").WithDescription("Clears the member's method and password without removing the membership. The member can be provisioned again with a later set request.").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapPut("/groups/{groupId}/type", owned.SetGroupType).WithSummary("Set an owned group to public or private").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapPost("/pull", owned.PullGroups).WithSummary("Pull server information for owned groups").WithDescription("The optional JSON body contains an object with a \"groups\" array of numeric group IDs. If no groups are specified, pulls every group owned by the authenticated user.").Produces<GroupSyncView>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapPost("/deploy", owned.DeployGroups).WithSummary("Deploy local configurations to owned groups").WithDescription("The optional JSON body contains an object with a \"groups\" array of numeric group IDs. If no groups are specified, deploys every group owned by the authenticated user.").Produces<GroupSyncView>().Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapGet("/nodes", (Delegate)owned.ListNodes).WithSummary("List nodes owned by the authenticated user").Produces<OwnedNodeView[]>().Produces(401).Produces(503);
    management.MapPost("/groups/{groupId}/nodes", owned.CreateNode).WithSummary("Create a node in an owned group").WithDescription("The request body contains the node name and details. The response returns the generated UUIDv7 node ID.").Produces<CreatedNodeView>(201).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapPut("/nodes/{nodeId}", owned.UpdateNode).WithSummary("Replace the details of an owned node").WithDescription("nodeId is the node UUID returned when the node was created or listed. Omitting tcpFastOpen or deactivated resets it to false.").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapPatch("/nodes/{nodeId}", owned.PatchNode).WithSummary("Update the name or TCP Fast Open setting of an owned node").WithDescription("Omitted fields keep their current values.").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
    management.MapDelete("/nodes/{nodeId}", owned.DeleteNode).WithSummary("Delete an owned node").Produces(204).Produces(400).Produces(401).Produces(403).Produces(404).Produces(409).Produces(503);
}

app.MapProbing(managementCredentials);

if (webhookAuthentication is not null)
{
    app.MapPost(botWebhookOptions.RoutePattern, (HttpContext context, TelegramBotWebhookService botService, CancellationToken cancellationToken) =>
        new TelegramWebhookEndpoint(webhookAuthentication, botService.UpdateWriter, app.Logger).HandleAsync(context, cancellationToken))
        .ExcludeFromDescription();
}

app.Run();
