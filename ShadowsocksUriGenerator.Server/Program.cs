using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.OpenApi;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Server.Controllers;
using ShadowsocksUriGenerator.Server.Utils;
using ShadowsocksUriGenerator.Services;
using ShadowsocksUriGenerator.Storage;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using Telegram.Bot.Types;

var builder = WebApplication.CreateBuilder(args);

bool useSqlite = builder.Configuration.GetValue<bool>("Storage:UseSqlite");
bool scheduledTasksEnabled = builder.Configuration.GetValue<bool>("ScheduledTasks:Enabled");
builder.Services.AddHttpClient();
builder.Services.AddSingleton<DataService>();
if (!useSqlite)
{
    builder.Services.AddHostedService(provider => provider.GetRequiredService<DataService>());
    if (scheduledTasksEnabled)
        builder.Services.AddHostedService<ScheduledTaskService>();
}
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
if (useSqlite && enableBotWebhook)
    throw new InvalidOperationException("The Telegram bot is not yet available with SQLite delivery mode.");

var sqliteStore = useSqlite ? await ApplicationDatabase.OpenAsync(Environment.CurrentDirectory) : null;
if (sqliteStore is not null)
{
    builder.Services.AddSingleton(sqliteStore);
    if (scheduledTasksEnabled)
        builder.Services.AddHostedService<SqliteScheduledTaskService>();
}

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

app.UseForwardedHeaders();

if (sqliteStore is not null)
{
    app.Use(async (context, next) =>
    {
        using var snapshot = await sqliteStore.LoadAsync(context.RequestAborted);
        context.Features.Set(snapshot);
        try
        {
            await next(context);
        }
        finally
        {
            context.Features.Set<StorageSnapshot>(null);
        }
    });
}

var ooc = ActivatorUtilities.CreateInstance<OOCv1Controller>(app.Services);
var sip008 = ActivatorUtilities.CreateInstance<SIP008Controller>(app.Services);
var shadowsocksGo = ActivatorUtilities.CreateInstance<ShadowsocksGoClientConfigController>(app.Services);
var singBox = ActivatorUtilities.CreateInstance<SingBoxOutboundConfigController>(app.Services);
app.MapGet("/ooc/v1/{id}", ooc.GetByUserId).WithTags("OOCv1").Produces<OOCv1ShadowsocksConfig>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain");
app.MapGet("/sip008/{id}", sip008.GetByUserId).WithTags("SIP008").Produces<SIP008Config>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain");
app.MapGet("/shadowsocks-go/clients/{id}", shadowsocksGo.GetByUserId).WithTags("ShadowsocksGoClientConfig").Produces<ShadowsocksGoConfig>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain");
app.MapGet("/sing-box/outbounds/{id}", singBox.GetByUserId).WithTags("SingBoxOutboundConfig").Produces<SingBoxConfig>().Produces<string>(400, "text/plain").Produces<string>(404, "text/plain");

if (enableBotWebhook)
{
    app.MapPost(botWebhookOptions.RoutePattern, HandleUpdateAsync);
}

app.Run();

static async Task<IResult> HandleUpdateAsync(Update update, TelegramBotWebhookService botService, CancellationToken cancellationToken = default)
{
    await botService.UpdateWriter.WriteAsync(update, cancellationToken);
    return TypedResults.Ok();
}
