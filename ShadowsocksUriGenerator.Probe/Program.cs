using ShadowsocksUriGenerator.Probing;
using System.Text;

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
catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException)
{
    Console.Error.WriteLine("Could not load the probe configuration.");
    return 1;
}

ProbeOptions[] probes;
try
{
    probes = ProbeOptions.Load(builder.Configuration);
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
