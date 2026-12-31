using ShadowsocksUriGenerator.Probing;
using System.Text;
using System.Text.Json;

try
{
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
{
}

HostApplicationBuilder builder;
try
{
    builder = Host.CreateApplicationBuilder(args);
}
catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException or UnauthorizedAccessException)
{
    // Parser messages can include configuration data. Report the location without echoing the input.
    if (ex.GetBaseException() is JsonException json)
    {
        string reason = json.Message.Contains("','", StringComparison.Ordinal) ? "Expected a comma or closing delimiter."
            : json.Message.Contains("':'", StringComparison.Ordinal) ? "Expected a colon after the property name."
            : json.Message.Contains("end of a string", StringComparison.OrdinalIgnoreCase) ? "Unterminated string."
            : "Check the JSON value and delimiters.";
        Console.Error.WriteLine($"Invalid probe configuration JSON at line {json.LineNumber + 1}, byte {json.BytePositionInLine + 1}. {reason}");
    }
    else if (ex.GetBaseException() is UnauthorizedAccessException)
        Console.Error.WriteLine("Permission denied reading the probe configuration. Check file permissions.");
    else
        Console.Error.WriteLine("Could not load the probe configuration.");
    return 1;
}

ProbeOptions[] probes;
try
{
    probes = ProbeOptions.Load(builder.Configuration);
    SocketMark.Validate(probes);
}
catch (InvalidDataException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

builder.Services.AddSystemd();
builder.Services.AddSingleton(probes);
builder.Services.AddHostedService<ProbeService>();
await builder.Build().RunAsync();
return 0;
