using Microsoft.VisualBasic.FileIO;
using ShadowsocksUriGenerator.Utils;
using TUnit.Assertions.Enums;

namespace ShadowsocksUriGenerator.Tests;

public class ReportHelperTests
{
    [Test]
    public async Task UserAndGroupNamesRoundTripThroughCsv()
    {
        string[] names = ["QA", "\"QA\"", "East, West", "Team \"A\", West"];
        var records = names.Select(name => (name, 12UL, 0UL)).ToArray();
        var (groups, users) = ReportHelper.GenerateDataUsageCSV(records, records);

        foreach (var (report, header) in new[] { (groups, "Group"), (users, "User") })
        {
            using var parser = new TextFieldParser(new StringReader(report));
            parser.SetDelimiters(",");
            await Assert.That(parser.ReadFields()).IsEquivalentTo(new[] { header, "Data Used", "Data Remaining" }, CollectionOrdering.Matching);
            foreach (var name in names)
                await Assert.That(parser.ReadFields()).IsEquivalentTo(new[] { name, "12", "" }, CollectionOrdering.Matching);
            await Assert.That(parser.EndOfData).IsTrue();
        }
    }

    [Test]
    [Arguments("\r")]
    [Arguments("\n")]
    [Arguments("\r\n")]
    public async Task LineBreaksStayInsideQuotedFields(string lineBreak)
    {
        var name = $"East{lineBreak}West";
        var (groups, users) = ReportHelper.GenerateDataUsageCSV([(name, 0, 7)], [(name, 0, 7)]);
        var row = $"\"{name}\",,7\r\n";
        await Assert.That(groups).IsEqualTo("Group,Data Used,Data Remaining\r\n" + row);
        await Assert.That(users).IsEqualTo("User,Data Used,Data Remaining\r\n" + row);
    }
}
