using ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling;
using ShadowsocksUriGenerator.Services;
using ShadowsocksUriGenerator.Storage;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHttpClient();
builder.Services.AddSingleton<DataService>();
builder.Services.AddSingleton(await ApplicationDatabase.OpenAsync(Environment.CurrentDirectory));
builder.Services.AddHostedService<LongPollingBotService>();

var host = builder.Build();
host.Run();
