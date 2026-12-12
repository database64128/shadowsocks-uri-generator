using System.Text;

namespace ShadowsocksUriGenerator.Utils;

public static class TableFormatting
{
    /// <summary>Writes a border with corner and column separators.</summary>
    public static void WriteBorder(StringBuilder builder, params ReadOnlySpan<int> widths)
    {
        ArgumentNullException.ThrowIfNull(builder);
        foreach (int width in widths)
        {
            if (width < 2)
                throw new ArgumentOutOfRangeException(nameof(widths), "Table columns must be at least two characters wide.");
            builder.Append('+').Append('-', width);
        }
        builder.AppendLine("+");
    }

    /// <summary>Writes a row with one space of padding on both sides of every cell.</summary>
    public static void AppendRow(
        StringBuilder builder,
        ReadOnlySpan<int> widths,
        ReadOnlySpan<bool> rightAligned,
        ReadOnlySpan<string> cells)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (widths.Length != cells.Length || rightAligned.Length != cells.Length)
            throw new ArgumentException("Table widths, alignments, and cells must have the same length.");

        for (int i = 0; i < cells.Length; i++)
        {
            int contentWidth = widths[i] - 2;
            if (contentWidth < 0)
                throw new ArgumentOutOfRangeException(nameof(widths), "Table columns must be at least two characters wide.");
            string content = rightAligned[i] ? cells[i].PadLeft(contentWidth) : cells[i].PadRight(contentWidth);
            builder.Append('|').Append(' ').Append(content).Append(' ');
        }
        builder.AppendLine("|");
    }
}
