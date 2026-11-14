using ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling;
using ShadowsocksUriGenerator.Services;
using ShadowsocksUriGenerator.Storage;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHttpClient();
builder.Services.AddSingleton<DataService>();
if (builder.Configuration.GetValue<bool>("Storage:UseSqlite"))
    builder.Services.AddSingleton(await ApplicationDatabase.OpenAsync(Environment.CurrentDirectory));
else
    builder.Services.AddHostedService(provider => provider.GetRequiredService<DataService>());
builder.Services.AddHostedService<LongPollingBotService>();

var host = builder.Build();
host.Run();
