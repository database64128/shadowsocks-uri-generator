using ShadowsocksUriGenerator.Utils;
using System.Text;

namespace ShadowsocksUriGenerator.Tests;

public class TableFormattingTests
{
    [Test]
    public async Task UsesPlusBordersAndOneSpaceOnBothSides()
    {
        var builder = new StringBuilder();
        int[] widths = [5, 9];
        bool[] rightAligned = [false, true];

        TableFormatting.WriteBorder(builder, widths);
        TableFormatting.AppendRow(builder, widths, rightAligned, ["A", "1"]);
        TableFormatting.WriteBorder(builder, widths);

        await Assert.That(builder.ToString()).IsEqualTo(
            $"+-----+---------+{Environment.NewLine}| A   |       1 |{Environment.NewLine}+-----+---------+{Environment.NewLine}");
    }
}
