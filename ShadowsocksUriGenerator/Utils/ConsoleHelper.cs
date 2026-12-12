namespace ShadowsocksUriGenerator.Utils;

public static class ConsoleHelper
{
    private const int DashBufferLength = 128;

    /// <summary>Gets the total width of a table column sized to its header and values, including the two padding characters.</summary>
    public static int MeasureTableColumn(string header, IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(values);
        return Math.Max(header.Length, values.Select(x => x.Length).DefaultIfEmpty(0).Max()) + 2;
    }

    /// <summary>Writes a table border to <paramref name="writer"/>.</summary>
    public static void WriteTableBorder(this TextWriter writer, params ReadOnlySpan<int> columnWidths)
    {
        ArgumentNullException.ThrowIfNull(writer);

        foreach (var columnWidth in columnWidths)
        {
            writer.Write('+');
            WriteDashes(writer, columnWidth);
        }

        writer.WriteLine("+");
    }

    /// <summary>Writes a table row with one space of padding on both sides of every cell.</summary>
    /// <param name="writer">The writer to write to.</param>
    /// <param name="columnWidths">Total width of each column, including the two padding characters.</param>
    /// <param name="cells">Cell values.</param>
    public static void WriteTableRow(this TextWriter writer, ReadOnlySpan<int> columnWidths, ReadOnlySpan<string> cells)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (columnWidths.Length != cells.Length)
            throw new ArgumentException("Table widths and cells must have the same length.");

        for (int i = 0; i < cells.Length; i++)
        {
            int contentWidth = columnWidths[i] - 2;
            if (contentWidth < 0)
                throw new ArgumentOutOfRangeException(nameof(columnWidths), "Table columns must be at least two characters wide.");
            writer.Write('|');
            writer.Write(' ');
            writer.Write(cells[i].PadRight(contentWidth));
            writer.Write(' ');
        }
        writer.WriteLine('|');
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

    private static void WriteDashes(TextWriter writer, int count)
    {
        if (count <= 0)
            return;

        Span<char> buffer = stackalloc char[Math.Min(count, DashBufferLength)];
        buffer.Fill('-');
        while (count > buffer.Length)
        {
            writer.Write(buffer);
            count -= buffer.Length;
        }
        writer.Write(buffer[..count]);
    }
}
