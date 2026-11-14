using System.Diagnostics;

namespace ShadowsocksUriGenerator.Tests;

public class SqlitePollingStartupTests
{
    [Test]
    public async Task RefusesToIgnoreLegacyFilesInSqliteMode()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-polling-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), "{}");
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
            var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling", configuration, "ss-uri-gen-chatbot-telegram-long-polling.dll"));
            var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add(dll);
            info.ArgumentList.Add("--Storage:UseSqlite=true");
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start polling bot.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await Assert.That(process.ExitCode).IsNotEqualTo(0);
            await Assert.That((await stdout) + (await stderr)).Contains("Run the rescue migrate-json command");
            await Assert.That(File.Exists(Path.Combine(directory, "data.db"))).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
