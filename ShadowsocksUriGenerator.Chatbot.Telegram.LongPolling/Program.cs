using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling;
using ShadowsocksUriGenerator.Storage;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSystemd();
builder.Services.AddHttpClient();
builder.Services.Configure<BotConfig>(builder.Configuration.GetSection(BotConfig.SectionName));
var contentRoot = builder.Environment.ContentRootPath;
var configuredDatabasePath = builder.Configuration["Storage:DatabasePath"];
var databasePath = string.IsNullOrWhiteSpace(configuredDatabasePath)
    ? Path.Combine(contentRoot, ApplicationDatabase.DefaultFileName)
    : Path.GetFullPath(configuredDatabasePath, contentRoot);
var databaseDirectory = Path.GetDirectoryName(databasePath) ?? contentRoot;
StorageDatabase? database = null;
try
{
    _ = BotService.ValidateBotToken(builder.Configuration[$"{BotConfig.SectionName}:{nameof(BotConfig.BotToken)}"]);
    database = await ApplicationDatabase.OpenAsync(databasePath, databaseDirectory);
}
catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException or InvalidDataException)
{
    database?.Dispose();
    Console.Error.WriteLine(ex.Message);
    Environment.ExitCode = 1;
    return;
}
builder.Services.AddSingleton(database);
builder.Services.AddSingleton(database.Options);
builder.Services.AddHostedService<LongPollingBotService>();

var host = builder.Build();
host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(database.Dispose);
host.Run();
