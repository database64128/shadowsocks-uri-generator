using ShadowsocksUriGenerator.Rescue.CLI;
using ShadowsocksUriGenerator.Utils;
using System.CommandLine;

var sourceDirOption = new Option<string>("--source-dir") { Description = "Directory containing legacy JSON data.", Required = true };
var databaseOption = new Option<string>("--database") { Description = "Path to a new SQLite database; existing files are never overwritten.", Required = true };
var migrateCommand = new Command("migrate-json", "Import legacy JSON data into a new SQLite database.")
        {
            sourceDirOption,
            databaseOption,
        };
migrateCommand.SetAction((parseResult, cancellationToken) => JsonMigration.RunAsync(parseResult.GetValue(sourceDirOption)!, parseResult.GetValue(databaseOption)!, cancellationToken));

var rootCommand = new RootCommand("Import legacy JSON data into a new SQLite database.")
        {
            migrateCommand,
        };

await using var consoleScope = ConsoleHelper.ConfigureUtf8Console();
return await rootCommand.Parse(args).InvokeAsync();
