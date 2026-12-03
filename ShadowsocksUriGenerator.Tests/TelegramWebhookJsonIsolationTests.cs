using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.Server;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Telegram.Bot.Types;

namespace ShadowsocksUriGenerator.Tests;

public class TelegramWebhookJsonIsolationTests
{
    [Test]
    public async Task EnablingWebhookJsonKeepsRegistrationContractAndTelegramDeserialization()
    {
        var services = new ServiceCollection();
        services.Configure<JsonOptions>(options =>
        {
            options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault;
            options.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
            options.SerializerOptions.IgnoreReadOnlyProperties = true;
        });
        services.AddTelegramWebhookJsonOptions();
        using var provider = services.BuildServiceProvider();

        var httpJsonOptions = provider.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var registration = JsonSerializer.Deserialize<RegisterUserRequest>(
            """{"username":"alice","registrationToken":"registration-token"}""",
            httpJsonOptions) ?? throw new InvalidOperationException("Registration request did not deserialize.");
        await Assert.That(registration.Username).IsEqualTo("alice");
        await Assert.That(registration.RegistrationToken).IsEqualTo("registration-token");

        using var response = JsonDocument.Parse(JsonSerializer.Serialize(
            new RegisteredUserResponse(17, "management-token"),
            httpJsonOptions));
        await Assert.That(response.RootElement.GetProperty("userId").GetInt32()).IsEqualTo(17);
        await Assert.That(response.RootElement.GetProperty("accessToken").GetString()).IsEqualTo("management-token");
        await Assert.That(response.RootElement.TryGetProperty("user_id", out _)).IsFalse();

        var webhookJsonOptions = provider.GetRequiredService<IOptions<TelegramWebhookJsonOptions>>().Value.SerializerOptions;
        var update = JsonSerializer.Deserialize<Update>(
            """{"update_id":42,"message":{"message_id":17,"date":0,"chat":{"id":1,"type":"private"},"from":{"id":1,"is_bot":false,"first_name":"Alice"},"text":"/help"}}""",
            webhookJsonOptions) ?? throw new InvalidOperationException("Telegram update did not deserialize.");
        var message = update.Message ?? throw new InvalidOperationException("Telegram message was not deserialized.");
        await Assert.That(update.Id).IsEqualTo(42);
        await Assert.That(message.Id).IsEqualTo(17);
        await Assert.That(message.Text).IsEqualTo("/help");
    }
}
