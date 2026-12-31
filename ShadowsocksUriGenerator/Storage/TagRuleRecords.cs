namespace ShadowsocksUriGenerator.Storage;

/// <summary>The quantifier and required probe status of one condition. The numeric values are persisted.</summary>
public enum TagRuleKind
{
    /// <summary>At least one probe is up.</summary>
    AnyUp = 0,
    /// <summary>Every probe is up.</summary>
    AllUp = 1,
    /// <summary>At least one probe is down.</summary>
    AnyDown = 2,
    /// <summary>Every probe is down.</summary>
    AllDown = 3,
}

/// <summary>A rule assigning a single node tag when all its conditions match.</summary>
public sealed class TagRuleRecord
{
    /// <summary>Gets or sets the numeric primary key.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the canonical spelling of the tag.</summary>
    public string Tag { get; set; } = "";

    /// <summary>Gets the probes grouped by condition kind.</summary>
    public List<TagRuleConditionRecord> Conditions { get; } = [];
}

/// <summary>One probe in one condition of a rule.</summary>
public sealed class TagRuleConditionRecord
{
    /// <summary>Gets or sets the rule ID.</summary>
    public int RuleId { get; set; }

    /// <summary>Gets or sets the condition kind.</summary>
    public TagRuleKind Kind { get; set; }

    /// <summary>Gets or sets the probe ID.</summary>
    public int ProbeId { get; set; }
}
