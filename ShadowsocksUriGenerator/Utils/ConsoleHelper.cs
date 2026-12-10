namespace ShadowsocksUriGenerator.Utils;

public static class ConsoleHelper
{
    private const int DashBufferLength = 128;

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
