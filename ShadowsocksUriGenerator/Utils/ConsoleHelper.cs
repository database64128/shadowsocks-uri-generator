using System.Text;

namespace ShadowsocksUriGenerator.Utils;

public static class ConsoleHelper
{
    /// <summary>Writes a table border to <paramref name="writer"/>.</summary>
    public static void WriteTableBorder(this TextWriter writer, params ReadOnlySpan<int> columnWidths)
    {
        ArgumentNullException.ThrowIfNull(writer);

        var builder = new StringBuilder();
        AppendTableBorderCore(builder, columnWidths);
        writer.Write(builder);
    }

    /// <summary>Appends a table border to <paramref name="builder"/>.</summary>
    public static StringBuilder AppendTableBorder(this StringBuilder builder, params ReadOnlySpan<int> columnWidths)
    {
        ArgumentNullException.ThrowIfNull(builder);

        AppendTableBorderCore(builder, columnWidths);
        return builder;
    }

    private static void AppendTableBorderCore(StringBuilder builder, ReadOnlySpan<int> columnWidths)
    {
        foreach (var columnWidth in columnWidths)
            builder.Append('+').Append('-', columnWidth);

        builder.AppendLine("+");
    }

    /// <summary>Writes a space-separated or one-per-line list of names to <paramref name="writer"/>.</summary>
    public static void WriteNameList(this TextWriter writer, IEnumerable<string> names, bool onePerLine = false)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(names);

        bool wroteAny = false;
        foreach (var name in names)
        {
            if (onePerLine)
            {
                writer.WriteLine(name);
                continue;
            }

            if (wroteAny)
                writer.Write(' ');
            if (name.Contains(' '))
            {
                writer.Write('"');
                writer.Write(name);
                writer.Write('"');
            }
            else
            {
                writer.Write(name);
            }
            wroteAny = true;
        }

        if (wroteAny && !onePerLine)
            writer.WriteLine();
    }
}
