using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;

using var consoleEncodingScope = ConsoleHelper.ConfigureUtf8OutputEncoding();
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSystemd();
LongPollingBotService.ConfigureHttpClient(
    builder.Services.AddHttpClient(BotService.HttpClientName));
builder.Services.Configure<BotConfig>(builder.Configuration.GetSection(BotConfig.SectionName));
StorageDatabase? database = null;
try
{
    _ = BotService.ValidateBotToken(builder.Configuration[$"{BotConfig.SectionName}:{nameof(BotConfig.BotToken)}"]);
    database = await ApplicationDatabase.OpenConnectionStringAsync(
        builder.Configuration.GetConnectionString(ApplicationDatabase.ConnectionStringName),
        builder.Environment.ContentRootPath,
        builder.Configuration[ApplicationDatabase.LegacyDatabasePathConfigurationKey]);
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
