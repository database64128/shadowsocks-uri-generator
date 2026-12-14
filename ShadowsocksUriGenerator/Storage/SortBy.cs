namespace ShadowsocksUriGenerator.Storage;

/// <summary>Selects the ordering of data usage listings.</summary>
public enum SortBy
{
    /// <summary>Orders by the default order ascending.</summary>
    DefaultAscending = 0,
    /// <summary>Orders by the default order descending.</summary>
    DefaultDescending = 1,
    /// <summary>Orders by name ascending.</summary>
    NameAscending = 2,
    /// <summary>Orders by name descending.</summary>
    NameDescending = 3,
    /// <summary>Orders by data used ascending.</summary>
    DataUsedAscending = 4,
    /// <summary>Orders by data used descending.</summary>
    DataUsedDescending = 5,
    /// <summary>Orders by data remaining ascending.</summary>
    DataRemainingAscending = 6,
    /// <summary>Orders by data remaining descending.</summary>
    DataRemainingDescending = 7,
}
