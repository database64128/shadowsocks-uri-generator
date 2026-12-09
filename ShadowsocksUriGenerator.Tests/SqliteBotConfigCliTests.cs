using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;

namespace ShadowsocksUriGenerator.Tests;

public class SqliteBotConfigCliTests
{
    [Test]
    public async Task ConfigWritesAreSerializedAndPreserveAssociations()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-bot-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.WriteAsync(db =>
            {
                db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" });
                db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(setters => setters.SetProperty(x => x.NextUserId, 2));
                db.BotSettings.Add(new BotSettingsRecord { Id = 1, BotToken = "test-token" });
                db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = 42, UserId = 1 });
                return Task.CompletedTask;
            });
            var results = await Task.WhenAll(
                Run(directory, ["config", "set", "--service-name", "Example"]),
                Run(directory, ["config", "set", "--allow-chat-association", "false"]));
            foreach (var (ExitCode, Output) in results)
                await Assert.That(ExitCode).IsEqualTo(0);
            var get = await Run(directory, ["config", "get"]);
            await Assert.That(get.ExitCode).IsEqualTo(0);
            await Assert.That(get.Output).Contains("Example");
            var saved = await store.ReadAsync(db => db.BotSettings.AsNoTracking().SingleAsync(x => x.Id == 1));
            await Assert.That(saved.BotToken).IsEqualTo("test-token");
            await Assert.That(saved.ServiceName).IsEqualTo("Example");
            await Assert.That(saved.AllowChatAssociation).IsFalse();
            await Assert.That(await store.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 42))).IsNotNull();
            await Assert.That(File.Exists(Path.Combine(directory, "TelegramBotConfig.json"))).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task DefaultConfigRefusesUnmigratedJson()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-bot-cli-legacy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "TelegramBotConfig.json"), "{}");
            var (ExitCode, Output) = await Run(directory, ["config", "get"]);
            await Assert.That(ExitCode).IsNotEqualTo(0);
            await Assert.That(Output).Contains("migrate-json");
            await Assert.That(File.Exists(Path.Combine(directory, "data.db"))).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(int ExitCode, string Output)> Run(string directory, string[] arguments)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.Chatbot.Telegram.CLI", configuration, "ss-uri-gen-chatbot-telegram.dll"));
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(dll);
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start bot configuration CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return (process.ExitCode, (await stdout) + (await stderr));
    }
}
