using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>
/// A lazily populated session over one database read. Only the sections a command
/// actually touches are materialized; the session must be disposed to release the
/// underlying connection.
/// </summary>
public sealed class DatabaseSession : IDisposable
{
    private readonly StorageContext? _db;
    private readonly bool _ownsDb;
    private readonly int _nextUserId;

    private Users? _users;
    private Nodes? _nodes;
    private Settings? _settings;
    private BotData? _bot;

    public DatabaseSession(long revision, Users users, Nodes nodes, Settings settings, BotData? bot = null)
    {
        Revision = revision;
        _users = users;
        _nodes = nodes;
        _settings = settings;
        _bot = bot;
        UsersLoaded = true;
        NodesLoaded = true;
        SettingsLoaded = true;
        BotLoaded = true;
    }

    internal DatabaseSession(StorageContext db, long revision, int nextUserId)
    {
        _db = db;
        _ownsDb = true;
        Revision = revision;
        _nextUserId = nextUserId;
    }

    public long Revision { get; }

    public bool UsersLoaded { get; private set; }
    public bool NodesLoaded { get; private set; }
    public bool SettingsLoaded { get; private set; }
    public bool BotLoaded { get; private set; }

    public Users Users
    {
        get
        {
            if (_users is null)
            {
                _users = StorageDatabase.LoadUsers(_db!, _nextUserId);
                UsersLoaded = true;
            }
            return _users;
        }
    }

    public Nodes Nodes
    {
        get
        {
            if (_nodes is null)
            {
                _nodes = StorageDatabase.LoadNodes(_db!);
                NodesLoaded = true;
            }
            return _nodes;
        }
    }

    public Settings Settings
    {
        get
        {
            if (_settings is null)
            {
                _settings = StorageDatabase.LoadSettings(_db!);
                SettingsLoaded = true;
            }
            return _settings;
        }
    }

    public BotData? Bot
    {
        get
        {
            if (!BotLoaded)
            {
                _bot = StorageDatabase.LoadBot(_db!);
                BotLoaded = true;
            }
            return _bot;
        }
        set
        {
            _bot = value;
            BotLoaded = true;
        }
    }

    public void Dispose()
    {
        _nodes?.Dispose();
        if (_ownsDb)
            _db?.Dispose();
    }
}
