using ShadowsocksUriGenerator.Server;
using System.Diagnostics;
using System.Text;

namespace ShadowsocksUriGenerator.Tests;

/// <summary>Runs the real API server on a free loopback port and collects its output.</summary>
internal sealed class ServerProcess : IAsyncDisposable
{
    private const string ListeningPrefix = "Now listening on: ";

    private readonly Process _process;
    private readonly StringBuilder _output = new();
    private readonly TaskCompletionSource<Uri> _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HttpClient Client { get; } = new() { Timeout = TimeSpan.FromSeconds(60) };

    private ServerProcess(ProcessStartInfo info)
    {
        _process = new Process { StartInfo = info, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => Collect(e.Data);
        _process.ErrorDataReceived += (_, e) => Collect(e.Data);
        _process.Exited += (_, _) => _listening.TrySetException(new InvalidOperationException("The API server exited before listening."));
    }

    public static async Task<ServerProcess> StartAsync(string directory, params string[] arguments)
    {
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { typeof(OnlineConfigEndpoints).Assembly.Location, "--urls", "http://127.0.0.1:0" }.Concat(arguments))
            info.ArgumentList.Add(argument);
        var server = new ServerProcess(info);
        try
        {
            server._process.Start();
            server._process.BeginOutputReadLine();
            server._process.BeginErrorReadLine();
            server.Client.BaseAddress = await server._listening.Task.WaitAsync(TimeSpan.FromSeconds(60));
            return server;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to start the API server: {await server.StopAsync()}", ex);
        }
    }

    /// <summary>Stops the server and returns everything it logged.</summary>
    public async Task<string> StopAsync()
    {
        if (!_process.HasExited)
            _process.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync();
        lock (_output)
            return _output.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _process.Dispose();
        Client.Dispose();
    }

    private void Collect(string? line)
    {
        if (line is null)
            return;
        lock (_output)
            _output.AppendLine(line);
        int start = line.IndexOf(ListeningPrefix, StringComparison.Ordinal);
        if (start >= 0)
            _listening.TrySetResult(new Uri(line[(start + ListeningPrefix.Length)..].Trim()));
    }
}
