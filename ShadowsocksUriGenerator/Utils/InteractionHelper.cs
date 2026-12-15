using System.Globalization;

namespace ShadowsocksUriGenerator.Utils;

/// <summary>Provides helper methods for parsing and formatting user-facing data sizes.</summary>
public static class InteractionHelper
{
    /// <summary>
    /// Tries to parse a data limit string.
    /// </summary>
    /// <param name="dataLimit">The data limit string to parse.</param>
    /// <param name="dataLimitInBytes">The parsed data limit in bytes.</param>
    /// <returns>True on successful parsing. False on failure.</returns>
    public static bool TryParseDataLimitString(ReadOnlySpan<char> dataLimit, out long dataLimitInBytes)
    {
        dataLimitInBytes = 0L;

        if (dataLimit.Length == 0)
            return false;

        var multiplier = dataLimit[^1] switch
        {
            'K' => 1024L,
            'M' => 1024L * 1024L,
            'G' => 1024L * 1024L * 1024L,
            'T' => 1024L * 1024L * 1024L * 1024L,
            'P' => 1024L * 1024L * 1024L * 1024L * 1024L,
            'E' => 1024L * 1024L * 1024L * 1024L * 1024L * 1024L,
            _ => 1L,
        };

        if (multiplier == 1L)
        {
            return long.TryParse(dataLimit, NumberStyles.None, CultureInfo.InvariantCulture, out dataLimitInBytes);
        }
        else if (long.TryParse(dataLimit.Slice(0, dataLimit.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var dataLimitBeforeMultiplication))
        {
            if (dataLimitBeforeMultiplication > long.MaxValue / multiplier)
                return false;
            dataLimitInBytes = dataLimitBeforeMultiplication * multiplier;
            return true;
        }
        else
        {
            return false;
        }
    }

    /// <summary>
    /// Converts a data representation in bytes
    /// to a human readable data string.
    /// </summary>
    /// <param name="dataInBytes">
    /// The amount of data in bytes.
    /// </param>
    /// <param name="middle_i">
    /// Whether to use 1024-based 'GiB', 'TiB' instead of 1000-based 'GB', 'TB'.
    /// Defaults to false, or 1000-based 'GB', 'TB'.
    /// </param>
    /// <param name="trailingB">
    /// Whether the returned string has a trailing 'B' representing bytes.
    /// Defaults to true, or 'GB', 'TB'.
    /// Set to false for 'G', 'T'.
    /// </param>
    /// <returns>
    /// A human readable string representation of the amount of data.
    /// </returns>
    public static string HumanReadableDataString(long dataInBytes, bool middle_i = false, bool trailingB = true)
    {
        if (middle_i)
            return HumanReadableDataString1024(dataInBytes, middle_i, trailingB);
        else
            return HumanReadableDataString1000(dataInBytes, trailingB);
    }

    /// <summary>
    /// Converts a data representation in bytes
    /// to a human readable data string
    /// using 1000 as the conversion rate.
    /// </summary>
    /// <param name="dataInBytes">
    /// The amount of data in bytes.
    /// </param>
    /// <param name="trailingB">
    /// Whether the returned string has a trailing 'B' representing bytes.
    /// Defaults to true, or 'GB', 'TB'.
    /// Set to false for 'G', 'T'.
    /// </param>
    /// <returns>
    /// A human readable string representation of the amount of data.
    /// </returns>
    public static string HumanReadableDataString1000(long dataInBytes, bool trailingB = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(dataInBytes);
        var stringTail = trailingB ? "B" : "";

        return dataInBytes switch
        {
            < 1000L => $"{dataInBytes}{(trailingB ? " B" : "")}",
            < 1000L * 1000L => $"{dataInBytes / 1000.0:G4} K{stringTail}",
            < 1000L * 1000L * 1000L => $"{dataInBytes / 1000.0 / 1000.0:G4} M{stringTail}",
            < 1000L * 1000L * 1000L * 1000L => $"{dataInBytes / 1000.0 / 1000.0 / 1000.0:G4} G{stringTail}",
            < 1000L * 1000L * 1000L * 1000L * 1000L => $"{dataInBytes / 1000.0 / 1000.0 / 1000.0 / 1000.0:G4} T{stringTail}",
            < 1000L * 1000L * 1000L * 1000L * 1000L * 1000L => $"{dataInBytes / 1000.0 / 1000.0 / 1000.0 / 1000.0 / 1000.0:G4} P{stringTail}",
            _ => $"{dataInBytes / 1000.0 / 1000.0 / 1000.0 / 1000.0 / 1000.0 / 1000.0:G4} E{stringTail}",
        };
    }

    /// <summary>
    /// Converts a data representation in bytes
    /// to a human readable data string
    /// using 1024 as the conversion rate.
    /// </summary>
    /// <param name="dataInBytes">
    /// The amount of data in bytes.
    /// </param>
    /// <param name="middle_i">
    /// Whether to return 'GiB', 'TiB' instead of 'GB', 'TB'.
    /// Defaults to true, or 'GiB', 'TiB'.
    /// This doesn't affect the conversion rate.
    /// </param>
    /// <param name="trailingB">
    /// Whether the returned string has a trailing 'B' representing bytes.
    /// Defaults to true, or 'GiB', 'TiB'.
    /// Set to false for 'Gi', 'Ti'.
    /// </param>
    /// <returns>
    /// A human readable string representation of the amount of data.
    /// </returns>
    public static string HumanReadableDataString1024(long dataInBytes, bool middle_i = true, bool trailingB = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(dataInBytes);
        var stringTail = $"{(middle_i ? "i" : "")}{(trailingB ? "B" : "")}";

        return dataInBytes switch
        {
            < 1024L => $"{dataInBytes}{(trailingB ? " B" : "")}",
            < 1024L * 1024L => $"{dataInBytes / 1024.0:G4} K{stringTail}",
            < 1024L * 1024L * 1024L => $"{dataInBytes / 1024.0 / 1024.0:G4} M{stringTail}",
            < 1024L * 1024L * 1024L * 1024L => $"{dataInBytes / 1024.0 / 1024.0 / 1024.0:G4} G{stringTail}",
            < 1024L * 1024L * 1024L * 1024L * 1024L => $"{dataInBytes / 1024.0 / 1024.0 / 1024.0 / 1024.0:G4} T{stringTail}",
            < 1024L * 1024L * 1024L * 1024L * 1024L * 1024L => $"{dataInBytes / 1024.0 / 1024.0 / 1024.0 / 1024.0 / 1024.0:G4} P{stringTail}",
            _ => $"{dataInBytes / 1024.0 / 1024.0 / 1024.0 / 1024.0 / 1024.0 / 1024.0:G4} E{stringTail}",
        };
    }
}
