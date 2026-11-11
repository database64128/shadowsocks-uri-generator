using System.CommandLine;
using System.Text;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal class Program
{
    private static Task<int> Main(string[] args)
    {
        var onlineConfigDirOption = new Option<string>("--online-config-dir")
        {
            Description = "Directory of generated online config.",
            Required = true,
        };
        var outputDirOption = new Option<string>("--output-dir")
        {
            Description = "Output directory.",
            Required = true,
        };

        var sourceDirOption = new Option<string>("--source-dir") { Description = "Directory containing legacy JSON data.", Required = true };
        var databaseOption = new Option<string>("--database") { Description = "Path to a new SQLite database; existing files are never overwritten.", Required = true };
        var migrateCommand = new Command("migrate-json", "Import legacy JSON data into a new SQLite database.")
        {
            sourceDirOption,
            databaseOption,
        };
        migrateCommand.SetAction((parseResult, cancellationToken) => JsonMigration.RunAsync(parseResult.GetValue(sourceDirOption)!, parseResult.GetValue(databaseOption)!, cancellationToken));

        var recoverySourceOption = new Option<string>("--online-config-dir") { Description = "Directory of generated online config.", Required = true };
        var recoveryDatabaseOption = new Option<string>("--database") { Description = "Path to a new SQLite database; existing files are never overwritten.", Required = true };
        var recoveryCommand = new Command("restore-db", "Recover users and nodes from generated online config into a new SQLite database.")
        {
            recoverySourceOption,
            recoveryDatabaseOption,
        };
        recoveryCommand.SetAction((parseResult, cancellationToken) => DatabaseRecovery.RunAsync(parseResult.GetValue(recoverySourceOption)!, parseResult.GetValue(recoveryDatabaseOption)!, cancellationToken));

        var rootCommand = new RootCommand("A rescue tool CLI for restoring ss-uri-gen config from generated online config directory.")
        {
            onlineConfigDirOption,
            outputDirOption,
            migrateCommand,
            recoveryCommand,
        };

        rootCommand.SetAction((parseResult, cancellationToken) =>
        {
            var onlineConfigDir = parseResult.GetValue(onlineConfigDirOption)!;
            var outputDir = parseResult.GetValue(outputDirOption)!;
            return HandleRootCommand(onlineConfigDir, outputDir, cancellationToken);
        });

        Console.OutputEncoding = Encoding.UTF8;
        return rootCommand.Parse(args).InvokeAsync();
    }

    private static async Task<int> HandleRootCommand(string onlineConfigDir, string outputDir, CancellationToken cancellationToken = default)
    {
        var (users, nodes, errMsgGetFromOC) = await Rescuers.FromOnlineConfig(onlineConfigDir, cancellationToken);
        if (errMsgGetFromOC is not null || users is null || nodes is null)
        {
            Console.WriteLine(errMsgGetFromOC);
            return -1;
        }

        var errMsgSaveJson = await Restorers.ToJsonFiles(outputDir, users, nodes, cancellationToken);
        if (errMsgSaveJson is not null)
        {
            Console.WriteLine(errMsgSaveJson);
            return -2;
        }

        return 0;
    }
}
