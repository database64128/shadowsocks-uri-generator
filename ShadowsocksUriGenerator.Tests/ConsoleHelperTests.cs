using ShadowsocksUriGenerator.Utils;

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
}
