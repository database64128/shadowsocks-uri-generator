using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;

namespace ShadowsocksUriGenerator.Tests;

public class PollingStartupTests
{
    private static string GetLongPollingDllPath()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling", configuration, "ss-uri-gen-chatbot-telegram-long-polling.dll"));
    }

    [Test]
    public async Task RefusesToIgnoreLegacyFilesByDefault()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-polling-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), "{}");
            var dll = GetLongPollingDllPath();
            var info = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { dll, "--TelegramBot:BotToken=123456:placeholder" },
            };
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start polling bot.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await Assert.That(process.ExitCode).IsNotEqualTo(0);
            await Assert.That((await stdout) + (await stderr)).Contains("Run the rescue migrate-json command");
            await Assert.That(File.Exists(Path.Combine(directory, "data.db"))).IsFalse();

            using var memoryProcess = Process.Start(new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { dll, "--ConnectionStrings:Storage=Data Source=:memory:", "--TelegramBot:BotToken=123456:placeholder" },
            }) ?? throw new InvalidOperationException("Failed to start polling bot.");
            var memErr = memoryProcess.StandardError.ReadToEndAsync();
            await memoryProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await Assert.That(memoryProcess.ExitCode).IsEqualTo(1);
            await Assert.That(await memErr).Contains("ConnectionStrings:Storage");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task MissingOrWhitespaceBotTokenFailsBeforeOpeningOrUpgradingV12Database()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-polling-v12-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            // Seed a v12 SQLite database so any premature database open would upgrade it to v13.
            using (var initial = await ApplicationDatabase.OpenAsync(directory))
            {
            }
            SqliteConnection.ClearAllPools();

            var dbPath = Path.Combine(directory, ApplicationDatabase.DefaultFileName);
            await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    {TestDatabase.RecreateV14NodesSql}
                    DROP TABLE "Settings";
                    CREATE TABLE "Settings" (
                        "Id" INTEGER NOT NULL CONSTRAINT "PK_Settings" PRIMARY KEY,
                        "UserDataUsageDefaultSortBy" INTEGER NOT NULL,
                        "GroupDataUsageDefaultSortBy" INTEGER NOT NULL,
                        "OutlineServerApplyDefaultUserOnAssociation" INTEGER NOT NULL,
                        "OutlineServerApplyDataLimitOnAssociation" INTEGER NOT NULL,
                        "OutlineServerGlobalDefaultUser" TEXT NOT NULL,
                        "ApiRequestConcurrency" INTEGER NOT NULL,
                        "SsmTrafficRetentionDays" INTEGER NOT NULL,
                        "ApiServerBaseUrl" TEXT NOT NULL,
                        "ApiServerSecretPath" TEXT NOT NULL,
                        "ServiceRunIntervalSecs" INTEGER NOT NULL,
                        "ServicePullFromServers" INTEGER NOT NULL,
                        "ServiceDeployToServers" INTEGER NOT NULL
                    );
                    INSERT INTO "Settings" VALUES (1, 0, 0, 1, 1, '', 32, 90, '', '', 300, 1, 1);
                    UPDATE "Revisions" SET "SchemaVersion" = 12 WHERE "Id" = 1;
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var dll = GetLongPollingDllPath();
            foreach (var args in new string[][] { [], ["--TelegramBot:BotToken=   "] })
            {
                var info = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = directory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                info.ArgumentList.Add(dll);
                foreach (var arg in args)
                    info.ArgumentList.Add(arg);
                // Simulate a deployment that still sets the removed TELEGRAM_BOT_TOKEN env var.
                info.Environment["TELEGRAM_BOT_TOKEN"] = "123456:legacy-env-token";

                using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start polling bot.");
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                await Assert.That(process.ExitCode).IsEqualTo(1);
                await Assert.That(await stderr).Contains("TelegramBot:BotToken");

                await using var verifyConn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
                await verifyConn.OpenAsync();
                await using var versionCmd = verifyConn.CreateCommand();
                versionCmd.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id = 1";
                await Assert.That(Convert.ToInt32(await versionCmd.ExecuteScalarAsync())).IsEqualTo(12);

                await using var colCmd = verifyConn.CreateCommand();
                colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Settings')";
                await Assert.That(Convert.ToInt32(await colCmd.ExecuteScalarAsync())).IsEqualTo(13);
            }

            // Once upgraded via CLI, non-default legacy scheduled task settings emit a clear warning to stderr.
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
            var cliDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.CLI", configuration, "ss-uri-gen.dll"));
            using var cliProcess = Process.Start(new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { cliDll, "settings", "get" },
            }) ?? throw new InvalidOperationException("Failed to start CLI.");
            var cliStderr = cliProcess.StandardError.ReadToEndAsync();
            await cliProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await Assert.That(cliProcess.ExitCode).IsEqualTo(0);
            var warningText = await cliStderr;
            await Assert.That(warningText).Contains("ServiceRunIntervalSecs=300");
            await Assert.That(warningText).Contains("ScheduledTasks");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RejectsLegacyStorageDatabasePathAndMissingReadWriteDatabaseAcrossHosts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-legacy-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var pollingDll = GetLongPollingDllPath();
            var serverDll = typeof(ShadowsocksUriGenerator.Server.OnlineConfigEndpoints).Assembly.Location;

            // 1. Residual Storage:DatabasePath in appsettings.json alongside default ConnectionStrings:Storage.
            var jsonDir = Path.Combine(directory, "json-case");
            Directory.CreateDirectory(jsonDir);
            await File.WriteAllTextAsync(
                Path.Combine(jsonDir, "appsettings.json"),
                """
                {
                  "ConnectionStrings": {
                    "Storage": "Data Source=data.db"
                  },
                  "Storage": {
                    "DatabasePath": "legacy-json.db"
                  },
                  "TelegramBot": {
                    "BotToken": "123456:placeholder"
                  }
                }
                """);
            foreach (var (dll, extraArgs) in new (string, string[])[]
            {
                (pollingDll, []),
                (serverDll, ["--urls", "http://127.0.0.1:0"]),
            })
            {
                var (code, err) = await RunHostExpectingExitAsync(jsonDir, dll, extraArgs, env: null);
                await Assert.That(code).IsEqualTo(1);
                await Assert.That(err).Contains("Storage:DatabasePath");
                await Assert.That(err).Contains("ConnectionStrings:Storage");
                await Assert.That(Directory.GetFiles(jsonDir, "*.db", SearchOption.AllDirectories).Length).IsEqualTo(0);
            }

            // 2. Residual Storage__DatabasePath environment variable, and 3. both old and new keys configured together.
            var envDir = Path.Combine(directory, "env-case");
            Directory.CreateDirectory(envDir);
            foreach (var (dll, extraArgs) in new (string, string[])[]
            {
                (pollingDll, ["--TelegramBot:BotToken=123456:placeholder"]),
                (pollingDll, ["--TelegramBot:BotToken=123456:placeholder", "--ConnectionStrings:Storage=Data Source=modern.db"]),
                (serverDll, ["--urls", "http://127.0.0.1:0"]),
                (serverDll, ["--urls", "http://127.0.0.1:0", "--ConnectionStrings:Storage=Data Source=modern.db"]),
            })
            {
                var env = new Dictionary<string, string> { ["Storage__DatabasePath"] = "legacy-env.db" };
                var (code, err) = await RunHostExpectingExitAsync(envDir, dll, extraArgs, env);
                await Assert.That(code).IsEqualTo(1);
                await Assert.That(err).Contains("Storage:DatabasePath");
                await Assert.That(err).Contains("ConnectionStrings:Storage");
                await Assert.That(Directory.GetFiles(envDir, "*.db", SearchOption.AllDirectories).Length).IsEqualTo(0);
            }

            // 4. Explicit Mode=ReadWrite against a missing database file refuses startup without creating the file.
            var rwDir = Path.Combine(directory, "rw-case");
            Directory.CreateDirectory(rwDir);
            foreach (var (dll, extraArgs) in new (string, string[])[]
            {
                (pollingDll, ["--TelegramBot:BotToken=123456:placeholder", "--ConnectionStrings:Storage=Data Source=missing-rw.db;Mode=ReadWrite"]),
                (serverDll, ["--urls", "http://127.0.0.1:0", "--ConnectionStrings:Storage=Data Source=missing-rw.db;Mode=ReadWrite"]),
            })
            {
                var (code, err) = await RunHostExpectingExitAsync(rwDir, dll, extraArgs, env: null);
                await Assert.That(code).IsEqualTo(1);
                await Assert.That(err).Contains("Mode=ReadWrite");
                await Assert.That(Directory.GetFiles(rwDir, "*.db", SearchOption.AllDirectories).Length).IsEqualTo(0);
            }
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RelativeDatabasePathResolvesAgainstWorkingDirectoryNotContentRoot()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-db-cwd-{Guid.NewGuid():N}");
        var workDir = Path.Combine(directory, "work");
        var nestedDir = Path.Combine(workDir, "nested");
        var contentRootDir = Path.Combine(directory, "content-root");
        Directory.CreateDirectory(nestedDir);
        Directory.CreateDirectory(contentRootDir);
        try
        {
            await using (await ServerProcess.StartAsync(
                workDir,
                $"--contentRoot={contentRootDir}",
                "--ConnectionStrings:Storage=Data Source=nested/custom.db"))
            {
            }

            await Assert.That(File.Exists(Path.Combine(nestedDir, "custom.db"))).IsTrue();
            await Assert.That(Directory.GetFiles(contentRootDir, "*.db", SearchOption.AllDirectories).Length).IsEqualTo(0);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(int ExitCode, string Stderr)> RunHostExpectingExitAsync(
        string workingDirectory,
        string dllPath,
        string[] extraArgs,
        IReadOnlyDictionary<string, string>? env)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(dllPath);
        foreach (var arg in extraArgs)
            info.ArgumentList.Add(arg);
        if (env is not null)
        {
            foreach (var (k, v) in env)
                info.Environment[k] = v;
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Failed to start {dllPath}.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        _ = await stdoutTask;
        return (process.ExitCode, await stderrTask);
    }
}
