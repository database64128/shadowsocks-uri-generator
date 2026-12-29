using System.Text;

namespace ShadowsocksUriGenerator.Utils;

/// <summary>Specifies horizontal text alignment for a console table column.</summary>
public enum TableColumnAlignment
{
    /// <summary>Aligns cell text to the left.</summary>
    Left,

    /// <summary>Aligns cell text to the right.</summary>
    Right,
}

/// <summary>Provides helper methods for formatting console tables and lists.</summary>
public static class ConsoleHelper
{
    private const int RepeatBufferLength = 128;
    private const int StdoutBufferSize = 16 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Configures <see cref="Console.OutputEncoding"/> to UTF-8 without a BOM and restores the previous encoding on disposal.
    /// </summary>
    /// <returns>A disposable scope that restores the previous output encoding when disposed.</returns>
    public static IDisposable ConfigureUtf8OutputEncoding() =>
        new OutputEncodingScope(TrySetOutputEncoding(Utf8NoBom));

    /// <summary>
    /// Configures console output to UTF-8 without a BOM with a buffered <see cref="Console.Out"/> writer,
    /// optionally configures standard input for Unicode input, and flushes and restores console state on disposal.
    /// </summary>
    /// <param name="configureInput">Whether to configure standard input decoding for interactive and redirected Unicode input.</param>
    /// <returns>An asynchronously disposable scope that flushes output and restores previous console state when disposed.</returns>
    public static IAsyncDisposable ConfigureUtf8Console(bool configureInput = false)
    {
        var previousOutputEncoding = TrySetOutputEncoding(Utf8NoBom);
        var originalOut = Console.Out;
        var stdout = new StreamWriter(Console.OpenStandardOutput(), Utf8NoBom, StdoutBufferSize)
        {
            AutoFlush = false,
        };
        Console.SetOut(stdout);

        Encoding? previousInputEncoding = null;
        TextReader? originalIn = null;
        StreamReader? stdin = null;
        if (configureInput)
        {
            if (Console.IsInputRedirected)
            {
                originalIn = Console.In;
                stdin = new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                Console.SetIn(stdin);
            }
            else if (OperatingSystem.IsWindows())
            {
                previousInputEncoding = TrySetInputEncoding(Encoding.Unicode);
            }
        }

        return new ConsoleScope(originalOut, stdout, previousOutputEncoding, originalIn, stdin, previousInputEncoding);
    }

    /// <summary>Gets the terminal display width of <paramref name="text"/>, counting wide runes and common status emojis as 2 columns.</summary>
    public static int GetDisplayWidth(ReadOnlySpan<char> text)
    {
        int width = 0;
        foreach (var rune in text.EnumerateRunes())
            width += GetRuneDisplayWidth(rune);
        return width;
    }

    /// <summary>Gets the total width of a table column sized to its header and values, including the two padding characters.</summary>
    public static int MeasureTableColumn(string header, IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(values);
        int maxWidth = GetDisplayWidth(header);
        foreach (string value in values)
            maxWidth = Math.Max(maxWidth, GetDisplayWidth(value));
        return maxWidth + 2;
    }

    /// <summary>Writes a table border to <paramref name="writer"/>.</summary>
    public static void WriteTableBorder(this TextWriter writer, params ReadOnlySpan<int> columnWidths)
    {
        ArgumentNullException.ThrowIfNull(writer);

        foreach (var columnWidth in columnWidths)
        {
            writer.Write('+');
            WriteRepeatedChar(writer, '-', columnWidth);
        }

        writer.WriteLine("+");
    }

    /// <summary>
    /// Writes a table row with one space of padding on both sides of every cell.
    /// The first column is left-aligned and subsequent columns are right-aligned.
    /// </summary>
    /// <param name="writer">The writer to write to.</param>
    /// <param name="columnWidths">Total width of each column, including the two padding characters.</param>
    /// <param name="cells">Cell values.</param>
    public static void WriteTableRow(this TextWriter writer, ReadOnlySpan<int> columnWidths, ReadOnlySpan<string> cells)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (columnWidths.Length != cells.Length)
            throw new ArgumentException("Table widths and cells must have the same length.");

        for (int i = 0; i < cells.Length; i++)
            WriteTableCell(writer, columnWidths[i], cells[i], i == 0 ? TableColumnAlignment.Left : TableColumnAlignment.Right);
        writer.WriteLine('|');
    }

    /// <summary>
    /// Writes a table row with one space of padding on both sides of every cell using explicit column alignments.
    /// </summary>
    /// <param name="writer">The writer to write to.</param>
    /// <param name="columnWidths">Total width of each column, including the two padding characters.</param>
    /// <param name="cells">Cell values.</param>
    /// <param name="alignments">Alignment for each column.</param>
    public static void WriteTableRow(
        this TextWriter writer,
        ReadOnlySpan<int> columnWidths,
        ReadOnlySpan<string> cells,
        ReadOnlySpan<TableColumnAlignment> alignments)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (columnWidths.Length != cells.Length || alignments.Length != cells.Length)
            throw new ArgumentException("Table widths, cells, and alignments must have the same length.");

        for (int i = 0; i < cells.Length; i++)
            WriteTableCell(writer, columnWidths[i], cells[i], alignments[i]);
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

    private static void WriteTableCell(TextWriter writer, int columnWidth, string cell, TableColumnAlignment alignment)
    {
        int contentWidth = columnWidth - 2;
        if (contentWidth < 0)
            throw new ArgumentOutOfRangeException(nameof(columnWidth), "Table columns must be at least two characters wide.");
        int padding = Math.Max(0, contentWidth - GetDisplayWidth(cell));
        writer.Write('|');
        writer.Write(' ');
        if (alignment == TableColumnAlignment.Right)
        {
            WriteRepeatedChar(writer, ' ', padding);
            writer.Write(cell);
        }
        else
        {
            writer.Write(cell);
            WriteRepeatedChar(writer, ' ', padding);
        }
        writer.Write(' ');
    }

    private static int GetRuneDisplayWidth(Rune rune)
    {
        int value = rune.Value;
        if (value is 0x200D or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF))
            return 0;
        if (value is 0x2705 or >= 0x1F000
            or (>= 0x1100 and <= 0x115F)
            or (>= 0x2329 and <= 0x232A)
            or (>= 0x2E80 and <= 0x303E)
            or (>= 0x3041 and <= 0x33FF)
            or (>= 0x3400 and <= 0x4DBF)
            or (>= 0x4E00 and <= 0xA4CF)
            or (>= 0xAC00 and <= 0xD7A3)
            or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFE10 and <= 0xFE19)
            or (>= 0xFE30 and <= 0xFE6F)
            or (>= 0xFF01 and <= 0xFF60)
            or (>= 0xFFE0 and <= 0xFFE6))
            return 2;
        return 1;
    }

    private static void WriteRepeatedChar(TextWriter writer, char ch, int count)
    {
        if (count <= 0)
            return;

        Span<char> buffer = stackalloc char[Math.Min(count, RepeatBufferLength)];
        buffer.Fill(ch);
        while (count > buffer.Length)
        {
            writer.Write(buffer);
            count -= buffer.Length;
        }
        writer.Write(buffer.Slice(0, count));
    }

    private static Encoding? TrySetOutputEncoding(Encoding encoding)
    {
        try
        {
            var previous = Console.OutputEncoding;
            if (previous.Equals(encoding))
                return null;
            Console.OutputEncoding = encoding;
            return previous;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static Encoding? TrySetInputEncoding(Encoding encoding)
    {
        try
        {
            var previous = Console.InputEncoding;
            if (previous.Equals(encoding))
                return null;
            Console.InputEncoding = encoding;
            return previous;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static void TryRestoreOutputEncoding(Encoding? previous)
    {
        if (previous is null)
            return;
        try
        {
            Console.OutputEncoding = previous;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
        }
    }

    private static void TryRestoreInputEncoding(Encoding? previous)
    {
        if (previous is null)
            return;
        try
        {
            Console.InputEncoding = previous;
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
        }
    }

    private sealed class OutputEncodingScope(Encoding? previousOutputEncoding) : IDisposable
    {
        public void Dispose() => TryRestoreOutputEncoding(previousOutputEncoding);
    }

    private sealed class ConsoleScope(
        TextWriter originalOut,
        StreamWriter stdout,
        Encoding? previousOutputEncoding,
        TextReader? originalIn,
        StreamReader? stdin,
        Encoding? previousInputEncoding) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await stdout.FlushAsync();
            }
            finally
            {
                Console.SetOut(originalOut);
                if (originalIn is not null)
                    Console.SetIn(originalIn);
                stdin?.Dispose();
                TryRestoreInputEncoding(previousInputEncoding);
                try
                {
                    await stdout.DisposeAsync();
                }
                finally
                {
                    TryRestoreOutputEncoding(previousOutputEncoding);
                }
            }
        }
    }
}
