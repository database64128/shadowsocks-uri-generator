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
            using (var snapshot = await store.LoadAsync())
            {
                snapshot.Users.AddUser("alice");
                snapshot.Bot = new BotData { BotToken = "test-token", ChatAssociations = { [42] = 1 } };
                await store.SaveAsync(snapshot);
            }
            var results = await Task.WhenAll(
                Run(directory, ["config", "set", "--service-name", "Example"]),
                Run(directory, ["config", "set", "--allow-chat-association", "false"]));
            foreach (var (ExitCode, Output) in results)
                await Assert.That(ExitCode).IsEqualTo(0);
            var get = await Run(directory, ["config", "get"]);
            await Assert.That(get.ExitCode).IsEqualTo(0);
            await Assert.That(get.Output).Contains("Example");
            using var saved = await store.LoadAsync();
            await Assert.That(saved.Bot!.BotToken).IsEqualTo("test-token");
            await Assert.That(saved.Bot.ServiceName).IsEqualTo("Example");
            await Assert.That(saved.Bot.AllowChatAssociation).IsFalse();
            await Assert.That(saved.Bot.ChatAssociations[42]).IsEqualTo(1);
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
