using System.Text.Json;

namespace ShadowsocksUriGenerator.Server;

internal sealed class TelegramWebhookJsonOptions
{
    public JsonSerializerOptions SerializerOptions { get; } = new(JsonSerializerDefaults.Web);
}

internal static class TelegramWebhookJsonOptionsServiceCollectionExtensions
{
    public static IServiceCollection AddTelegramWebhookJsonOptions(this IServiceCollection services)
    {
        services.ConfigureTelegramBot<TelegramWebhookJsonOptions>(options => options.SerializerOptions);
        return services;
    }
}
