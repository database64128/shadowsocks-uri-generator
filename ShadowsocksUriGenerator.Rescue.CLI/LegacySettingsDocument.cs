using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal sealed class LegacySettingsDocument
{
    public int Version { get; set; } = 1;
    public SortBy UserDataUsageDefaultSortBy { get; set; } = SortBy.DefaultAscending;
    public SortBy GroupDataUsageDefaultSortBy { get; set; } = SortBy.DataUsedDescending;
    public bool OutlineServerApplyDefaultUserOnAssociation { get; set; } = true;
    public bool OutlineServerApplyDataLimitOnAssociation { get; set; } = true;
    public string OutlineServerGlobalDefaultUser { get; set; } = "";
    public int ApiRequestConcurrency { get; set; } = 32;
    public string ApiServerBaseUrl { get; set; } = "";
    public string ApiServerSecretPath { get; set; } = "";
    public int ServiceRunIntervalSecs { get; set; } = 900;
    public bool ServicePullFromServers { get; set; } = true;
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
