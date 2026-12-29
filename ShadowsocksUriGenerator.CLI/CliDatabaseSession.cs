using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.CLI;

internal sealed class CliDatabaseSession : IDisposable
{
    private StorageDatabase? _store;

    public async Task<StorageDatabase> OpenAsync(CancellationToken cancellationToken = default) =>
        _store ??= await ApplicationDatabase.OpenAsync(Environment.CurrentDirectory, cancellationToken);

    public void Dispose()
    {
        _store?.Dispose();
        _store = null;
    }
}
