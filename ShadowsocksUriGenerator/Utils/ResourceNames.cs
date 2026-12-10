using System.Globalization;

namespace ShadowsocksUriGenerator.Utils;

public static class ResourceNames
{
    public static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 128 && name is not "." and not ".." &&
        !name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format || c is '/' or '\\');
}
