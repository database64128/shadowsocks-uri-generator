using ShadowsocksUriGenerator.Rescue.CLI;
using System.CommandLine;
using System.Text;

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

var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
Console.OutputEncoding = utf8NoBom;
await using var stdout = new StreamWriter(Console.OpenStandardOutput(), utf8NoBom, 16 * 1024)
{
    AutoFlush = false,
};
Console.SetOut(stdout);
try
{
    return await rootCommand.Parse(args).InvokeAsync();
}
finally
{
    await stdout.FlushAsync();
}
