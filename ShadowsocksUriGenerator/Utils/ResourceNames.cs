using System.Globalization;

namespace ShadowsocksUriGenerator.Utils;

/// <summary>Provides validation helpers for resource names.</summary>
public static class ResourceNames
{
    /// <summary>The maximum allowed character length of a resource name.</summary>
    public const int MaxLength = 128;

    /// <summary>Returns whether <paramref name="name"/> is a valid resource name.</summary>
    public static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= MaxLength && name is not "." and not ".." &&
        !name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format || c is '/' or '\\');
}
