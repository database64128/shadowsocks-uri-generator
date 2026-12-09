using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal sealed class LegacySettingsDocument
{
    public int Version { get; set; }
    public SortBy UserDataUsageDefaultSortBy { get; set; }
    public SortBy GroupDataUsageDefaultSortBy { get; set; }
    public bool OutlineServerApplyDefaultUserOnAssociation { get; set; }
    public bool OutlineServerApplyDataLimitOnAssociation { get; set; }
    public string OutlineServerGlobalDefaultUser { get; set; } = "";
    public int ApiRequestConcurrency { get; set; }
    public string ApiServerBaseUrl { get; set; } = "";
    public string ApiServerSecretPath { get; set; } = "";
    public int ServiceRunIntervalSecs { get; set; }
    public bool ServicePullFromServers { get; set; }
    public bool ServiceDeployToServers { get; set; }

    public void Update()
    {
        if (Version is < 0 or > 1)
            throw new InvalidDataException($"Unsupported settings version {Version}; supported versions are 0 through 1.");
    }

    public SettingsRecord ToRecord() => new()
    {
        Id = 1,
        UserDataUsageDefaultSortBy = UserDataUsageDefaultSortBy,
        GroupDataUsageDefaultSortBy = GroupDataUsageDefaultSortBy,
        OutlineServerApplyDefaultUserOnAssociation = OutlineServerApplyDefaultUserOnAssociation,
        OutlineServerApplyDataLimitOnAssociation = OutlineServerApplyDataLimitOnAssociation,
        OutlineServerGlobalDefaultUser = OutlineServerGlobalDefaultUser,
        ApiRequestConcurrency = ApiRequestConcurrency,
        ApiServerBaseUrl = ApiServerBaseUrl,
        ApiServerSecretPath = ApiServerSecretPath,
        ServiceRunIntervalSecs = ServiceRunIntervalSecs,
        ServicePullFromServers = ServicePullFromServers,
        ServiceDeployToServers = ServiceDeployToServers,
    };
}
