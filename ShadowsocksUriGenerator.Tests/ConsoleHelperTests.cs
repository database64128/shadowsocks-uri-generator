using ShadowsocksUriGenerator.Utils;
using System.Text;

namespace ShadowsocksUriGenerator.Tests;

public class ConsoleHelperTests
{
    [Test]
    public async Task WritesTableBorderToTextWriter()
    {
        using var writer = new StringWriter();

        writer.WriteTableBorder(3, 5);

        await Assert.That(writer.ToString()).IsEqualTo($"+---+-----+{Environment.NewLine}");
    }

    [Test]
    public async Task WritesLongTableBorderToTextWriter()
    {
        using var writer = new StringWriter();

        writer.WriteTableBorder(130, 300);

        await Assert.That(writer.ToString()).IsEqualTo($"+{new string('-', 130)}+{new string('-', 300)}+{Environment.NewLine}");
    }

    [Test]
    public async Task WritesTableRowsWithLeftFirstColumnAndRightOtherColumnsByDefault()
    {
        using var writer = new StringWriter { NewLine = "\n" };
        int[] widths = [5, 9, 10];

        writer.WriteTableBorder(widths);
        writer.WriteTableRow(widths, ["A", "Total", "Download"]);
        writer.WriteTableRow(widths, ["u1", "1.5 GiB", "512 MiB"]);
        writer.WriteTableBorder(widths);

        await Assert.That(writer.ToString()).IsEqualTo(
            "+-----+---------+----------+\n" +
            "| A   |   Total | Download |\n" +
            "| u1  | 1.5 GiB |  512 MiB |\n" +
            "+-----+---------+----------+\n");
    }

    [Test]
    public async Task WritesTableRowsWithExplicitAlignments()
    {
        using var writer = new StringWriter { NewLine = "\n" };
        int[] widths = [4, 7, 10];
        ReadOnlySpan<TableColumnAlignment> alignments = [TableColumnAlignment.Right, TableColumnAlignment.Left, TableColumnAlignment.Right];

        writer.WriteTableBorder(widths);
        writer.WriteTableRow(widths, ["ID", "User", "Groups"], alignments);
        writer.WriteTableRow(widths, ["1", "alice", "3"], alignments);
        writer.WriteTableBorder(widths);

        await Assert.That(writer.ToString()).IsEqualTo(
            "+----+-------+----------+\n" +
            "| ID | User  |   Groups |\n" +
            "|  1 | alice |        3 |\n" +
            "+----+-------+----------+\n");
    }

    [Test]
    public async Task MeasuresAndAlignsWideEmojiCellsByDisplayWidth()
    {
        using var writer = new StringWriter { NewLine = "\n" };
        int statusWidth = ConsoleHelper.MeasureTableColumn("Status", ["✅", "🛑"]);
        int[] widths = [statusWidth, 6];
        ReadOnlySpan<TableColumnAlignment> alignments = [TableColumnAlignment.Right, TableColumnAlignment.Left];

        writer.WriteTableBorder(widths);
        writer.WriteTableRow(widths, ["Status", "Node"], alignments);
        writer.WriteTableRow(widths, ["✅", "n1"], alignments);
        writer.WriteTableRow(widths, ["🛑", "n2"], alignments);
        writer.WriteTableBorder(widths);

        await Assert.That(statusWidth).IsEqualTo(8);
        await Assert.That(ConsoleHelper.GetDisplayWidth("✅")).IsEqualTo(2);
        await Assert.That(ConsoleHelper.GetDisplayWidth("🛑")).IsEqualTo(2);
        await Assert.That(ConsoleHelper.GetDisplayWidth("中文")).IsEqualTo(4);
        await Assert.That(writer.ToString()).IsEqualTo(
            "+--------+------+\n" +
            "| Status | Node |\n" +
            "|     ✅ | n1   |\n" +
            "|     🛑 | n2   |\n" +
            "+--------+------+\n");
    }

    [Test]
    public async Task WritesQuotedNameList()
    {
        using var writer = new StringWriter { NewLine = "\n" };

        writer.WriteNameList(["alice", "bob smith"]);

        await Assert.That(writer.ToString()).IsEqualTo("alice \"bob smith\"\n");
    }

    [Test]
    public async Task WritesOneNamePerLine()
    {
        using var writer = new StringWriter { NewLine = "\n" };

        writer.WriteNameList(["alice", "bob"], onePerLine: true);

        await Assert.That(writer.ToString()).IsEqualTo("alice\nbob\n");
    }

    [Test]
    [NotInParallel]
    public async Task ConfigureUtf8OutputEncodingSetsNoBomUtf8AndRestoresPrevious()
    {
        var original = Console.OutputEncoding;
        try
        {
            try
            {
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
            {
                return;
            }

            var beforeScope = Console.OutputEncoding;
            using (ConsoleHelper.ConfigureUtf8OutputEncoding())
            {
                await Assert.That(Console.OutputEncoding.CodePage).IsEqualTo(Encoding.UTF8.CodePage);
                await Assert.That(Console.OutputEncoding.GetPreamble().Length).IsEqualTo(0);
            }

            await Assert.That(Console.OutputEncoding.Equals(beforeScope)).IsTrue();
        }
        finally
        {
            try
            {
                Console.OutputEncoding = original;
            }
            catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
            {
            }
        }
    }
}
