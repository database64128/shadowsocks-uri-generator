using System.Text.Json;

namespace ShadowsocksUriGenerator.Server;

public sealed class TelegramWebhookJsonOptions
{
    public JsonSerializerOptions SerializerOptions { get; } = new(JsonSerializerDefaults.Web);
}

public static class TelegramWebhookJsonOptionsServiceCollectionExtensions
{
    public static IServiceCollection AddTelegramWebhookJsonOptions(this IServiceCollection services)
    {
        services.ConfigureTelegramBot<TelegramWebhookJsonOptions>(options => options.SerializerOptions);
        return services;
    }
}
