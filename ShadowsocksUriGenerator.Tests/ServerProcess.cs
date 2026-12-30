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
    private readonly List<string> _addresses = [];
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets the listening addresses. Kestrel binds configured endpoints in the alphabetical order of their names.</summary>
    public IReadOnlyList<string> Addresses => _addresses;

    public HttpClient Client { get; } = new() { Timeout = TimeSpan.FromSeconds(60) };

    private ServerProcess(ProcessStartInfo info)
    {
        _process = new Process { StartInfo = info, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, e) => Collect(e.Data);
        _process.ErrorDataReceived += (_, e) => Collect(e.Data);
        _process.Exited += (_, _) => _started.TrySetException(new InvalidOperationException("The API server exited before listening."));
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
            await server._started.Task.WaitAsync(TimeSpan.FromSeconds(60));
            server.Client.BaseAddress = new Uri(server.Addresses[0]);
            return server;
        }
        catch (Exception ex)
        {
            string output = await server.StopAsync();
            throw new InvalidOperationException($"Failed to start the API server (exit code {server._process.ExitCode}): {output}", ex);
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
            _addresses.Add(line[(start + ListeningPrefix.Length)..].Trim());
        else if (line.Contains("Application started.", StringComparison.Ordinal))
            _started.TrySetResult();
    }
}
