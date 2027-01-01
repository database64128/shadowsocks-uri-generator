using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;
using static ShadowsocksUriGenerator.Storage.TagRuleKind;

namespace ShadowsocksUriGenerator.Tests;

public sealed class TagRuleDatabaseTests
{
    [Test]
    [Arguments(TagRuleKind.AnyUp, true, true, false)]
    [Arguments(TagRuleKind.AllUp, true, false, false)]
    [Arguments(TagRuleKind.AnyDown, false, true, true)]
    [Arguments(TagRuleKind.AllDown, false, false, true)]
    public async Task Quantifiers(TagRuleKind kind, bool bothUp, bool mixed, bool bothDown)
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.AddNodeAsync();
        var (_, first) = await fixture.AddProbeAsync(name: "a", threshold: 1);
        var (_, second) = await fixture.AddProbeAsync(name: "b", threshold: 1);
        var rules = new TagRuleDatabase(fixture.Store.Options);
        await rules.AddAsync("tag", new Dictionary<TagRuleKind, string[]> { [kind] = ["a", "b"] });
        async Task CheckAsync(bool expected)
        {
            var view = await rules.ExplainAsync("alpha", "node");
            await Assert.That(view!.Assignments["TAG"]).IsEqualTo(expected);
            await Assert.That(view.Rules.Single().Result).IsEqualTo(expected ? TagRuleResult.Matched : TagRuleResult.NotMatched);
        }
        await CheckAsync(bothUp);
        await fixture.ReportAsync(first, await fixture.StartRunAsync(first, "a"), ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await CheckAsync(mixed);
        await fixture.ReportAsync(second, await fixture.StartRunAsync(second, "b"), ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await CheckAsync(bothDown);
    }

    [Test]
    public async Task ProbeabilityGatesTheEntireRuleBeforeCombiningAlternatives()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.AddNodeAsync();
        await fixture.AddProbeAsync();
        await fixture.AddProbeAsync("bob", "excluded");
        var rules = new TagRuleDatabase(fixture.Store.Options);
        foreach (var kind in Enum.GetValues<TagRuleKind>())
        {
            await rules.AddAsync(kind.ToString(), new Dictionary<TagRuleKind, string[]> { [kind] = ["probe", "excluded"] });
            await rules.AddAsync("none", new Dictionary<TagRuleKind, string[]> { [kind] = ["excluded"] });
        }
        await rules.AddAsync("mixed", new Dictionary<TagRuleKind, string[]> { [AnyDown] = ["probe"], [AllUp] = ["excluded"] });
        var result = (await rules.ExplainAsync("alpha", "node"))!;
        await Assert.That(result.Assignments["AnyUp"]).IsTrue();
        await Assert.That(result.Assignments["AnyDown"]).IsFalse();
        foreach (string tag in new[] { "AllUp", "AllDown", "none", "mixed" })
            await Assert.That(result.Assignments[tag]).IsNull();
        await Assert.That(result.Rules.Count(x => x.Result == TagRuleResult.NotApplicable && x.BlockingProbes.SequenceEqual(["excluded"]))).IsEqualTo(7);
        await Assert.That(result.Probes[0].Observation).Contains("default Up");
        await Assert.That(result.Probes[1].UnprobeableReason).Contains("credential");
    }

    [Test]
    public async Task CanonicalSpellingUsesTheFirstPositionAndLeavesPsksAndUnrelatedTagsAlone()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.Nodes.AddAsync("alpha", "node", "192.0.2.1", 80, null, null, null, null, null,
            ["first", "ÉTÉ", "middle", "été", "FIRST", "last"], ["été", "ÉTÉ"]);
        await fixture.AddProbeAsync();
        var rules = new TagRuleDatabase(fixture.Store.Options);
        var added = await rules.AddAsync("Été", new Dictionary<TagRuleKind, string[]> { [AnyUp] = ["1", "probe"] });
        await Assert.That(added.ChangedNodes).IsEqualTo(1);
        var node = (await fixture.Nodes.GetAsync("alpha", "node"))!;
        await Assert.That(node.Tags.SequenceEqual(["first", "Été", "middle", "FIRST", "last"])).IsTrue();
        await Assert.That(node.IdentityPsks.SequenceEqual(["été", "ÉTÉ"])).IsTrue();
        await Assert.That((await rules.ListAsync()).Single().Conditions[AnyUp].Length).IsEqualTo(1);
        long revision = await fixture.Store.GetRevisionAsync();
        var noChange = await rules.EditAsync(1, null, new Dictionary<TagRuleKind, string[]> { [AnyUp] = ["probe"] });
        await Assert.That(noChange.ChangedNodes).IsEqualTo(0);
        await Assert.That(await fixture.Store.GetRevisionAsync()).IsEqualTo(revision);
        await rules.EditAsync(1, null, new Dictionary<TagRuleKind, string[]> { [AnyUp] = [], [AnyDown] = ["probe"] });
        node = (await fixture.Nodes.GetAsync("alpha", "node"))!;
        await Assert.That(node.Tags.SequenceEqual(["first", "middle", "FIRST", "last"])).IsTrue();
        await Assert.That(node.IdentityPsks.SequenceEqual(["été", "ÉTÉ"])).IsTrue();
    }

    [Test]
    public async Task FullAndProbeScopedSyncPreserveManualAndInapplicableDuplicates()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        int group = await fixture.AddGroupAsync(owner: "alice");
        var (_, hash) = await fixture.AddProbeAsync(threshold: 1);
        await fixture.AddProbeAsync("bob", "outside");
        var rules = new TagRuleDatabase(fixture.Store.Options);
        await rules.AddAsync("A", new Dictionary<TagRuleKind, string[]> { [AnyUp] = ["probe"] });
        await rules.AddAsync("B", new Dictionary<TagRuleKind, string[]> { [AnyUp] = ["outside"] });

        var owned = new OwnedResourceDatabase(fixture.Store.Options);
        var details = new OwnedNodeDetails("example.org", 80, null, null, null, null, false,
            ["HK", "b", "a", "B", "hk", "A", "b", "HK"], []);
        await owned.CreateNodeAsync(1, group, "node", details);
        var node = (await fixture.Nodes.GetAsync("alpha", "node"))!;
        await Assert.That(node.Tags.SequenceEqual(["HK", "b", "A", "B", "hk", "b", "HK"])).IsTrue();

        await fixture.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        node = (await fixture.Nodes.GetAsync("alpha", "node"))!;
        await Assert.That(node.Tags.SequenceEqual(["HK", "b", "B", "hk", "b", "HK"])).IsTrue();
    }

    [Test]
    [Arguments("id:+1")]
    [Arguments("id: 1")]
    [Arguments("id:1 ")]
    [Arguments("+1")]
    [Arguments(" 1")]
    [Arguments("1 ")]
    public async Task NumericProbeIdsRejectSignsAndWhitespace(string value)
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddProbeAsync();
        var rules = new TagRuleDatabase(fixture.Store.Options);
        await Assert.That(() => rules.AddAsync("tag", new Dictionary<TagRuleKind, string[]> { [AnyUp] = [value] })).Throws<ArgumentException>();
    }

    [Test]
    public async Task ValidateBeforeChangingRulesOrTags()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddProbeAsync();
        var rules = new TagRuleDatabase(fixture.Store.Options);
        var valid = new Dictionary<TagRuleKind, string[]> { [AnyUp] = ["probe"] };
        await rules.AddAsync("Été", valid);
        foreach (string tag in new[] { "", " ", "a\nb", new string('a', 513), "été" })
            await Assert.That(() => rules.AddAsync(tag, valid)).Throws<ArgumentException>();
        foreach (string[] invalid in new string[][] { [], ["12345"], ["id:12345"], ["probe", "missing"] })
            await Assert.That(() => rules.EditAsync(1, null, new Dictionary<TagRuleKind, string[]> { [AnyUp] = invalid })).Throws<ArgumentException>();
        await Assert.That(() => rules.AddAsync("new", new Dictionary<TagRuleKind, string[]>())).Throws<ArgumentException>();
        await Assert.That(() => rules.EditAsync(1, "ÉTÉ", valid)).Throws<ArgumentException>();
        await Assert.That(() => rules.RemoveAsync([1, 12345])).Throws<ArgumentException>();
        await Assert.That((await rules.ListAsync()).Single().Tag).IsEqualTo("Été");
    }

    [Test]
    public async Task RenameAndRemovalRespectSurvivingRulesAndFormerApplicability()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.Groups.AddAsync(["private"], null, false, null, null);
        await fixture.AddNodeAsync();
        await fixture.AddNodeAsync("plugin", plugin: "plugin");
        await fixture.AddNodeAsync("other", group: "private");
        await fixture.Nodes.EditTagsAsync([], true, [], true, false, ["TAG"], []);
        await fixture.AddProbeAsync();
        var rules = new TagRuleDatabase(fixture.Store.Options);
        var up = new Dictionary<TagRuleKind, string[]> { [AnyUp] = ["probe"] };
        await rules.AddAsync("old", up);
        var renamed = await rules.EditAsync(1, "tag", up);
        await Assert.That(renamed.RetainedTags.Single()).IsEqualTo("old");
        await rules.AddAsync("tag", up);
        var partial = await rules.RemoveAsync([1], removeAssignedTags: true);
        await Assert.That(partial.ChangedNodes).IsEqualTo(0);
        await Assert.That((await fixture.Nodes.GetAsync("alpha", "node"))!.Tags.SequenceEqual(["tag", "old"])).IsTrue();
        var retired = await rules.RemoveAsync([2], removeAssignedTags: true);
        await Assert.That(retired.ChangedNodes).IsEqualTo(1);
        await Assert.That((await fixture.Nodes.GetAsync("alpha", "node"))!.Tags.Single()).IsEqualTo("old");
        await Assert.That((await fixture.Nodes.GetAsync("alpha", "plugin"))!.Tags.Single()).IsEqualTo("TAG");
        await Assert.That((await fixture.Nodes.GetAsync("private", "other"))!.Tags.Single()).IsEqualTo("TAG");
        var last = await rules.AddAsync("keep", up);
        await rules.RemoveAsync([last.Rules.Single().Id]);
        await Assert.That((await fixture.Nodes.GetAsync("alpha", "node"))!.Tags.SequenceEqual(["old", "keep"])).IsTrue();
    }

    [Test]
    public async Task SynchronizationFailureRollsBackTheRule()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.AddNodeAsync();
        await fixture.AddProbeAsync();
        await fixture.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER FailTags BEFORE INSERT ON NodeValues BEGIN SELECT RAISE(ABORT, 'failed'); END;
            """));
        var rules = new TagRuleDatabase(fixture.Store.Options);
        long revision = await fixture.Store.GetRevisionAsync();
        await Assert.That(() => rules.AddAsync("tag", new Dictionary<TagRuleKind, string[]> { [AnyUp] = ["probe"] })).Throws<SqliteException>();
        await Assert.That(await rules.ListAsync()).IsEmpty();
        await Assert.That(await fixture.Store.GetRevisionAsync()).IsEqualTo(revision);
    }
}
