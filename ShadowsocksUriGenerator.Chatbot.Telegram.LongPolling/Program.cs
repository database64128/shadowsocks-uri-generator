using ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling;
using ShadowsocksUriGenerator.Storage;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHttpClient();
var database = await ApplicationDatabase.OpenAsync(Environment.CurrentDirectory);
builder.Services.AddSingleton(database);
builder.Services.AddSingleton(database.Options);
builder.Services.AddHostedService<LongPollingBotService>();

var host = builder.Build();
host.Run();
