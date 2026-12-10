using System.CommandLine;
using System.Text;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal class Program
{
    private static async Task<int> Main(string[] args)
    {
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

        Console.OutputEncoding = Encoding.UTF8;
        await using var stdout = new StreamWriter(Console.OpenStandardOutput(), Console.OutputEncoding, 16 * 1024)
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
    }
}
