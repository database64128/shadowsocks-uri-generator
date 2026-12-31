using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Entity Framework Core context for the application SQLite database.</summary>
public sealed class StorageContext(DbContextOptions<StorageContext> options) : DbContext(options)
{
    /// <summary>Gets the revisions table.</summary>
    public DbSet<RevisionRecord> Revisions => Set<RevisionRecord>();
    /// <summary>Gets the users table.</summary>
    public DbSet<UserRecord> Users => Set<UserRecord>();
    /// <summary>Gets the group memberships table.</summary>
    public DbSet<MembershipRecord> Memberships => Set<MembershipRecord>();
    /// <summary>Gets the groups table.</summary>
    public DbSet<GroupRecord> Groups => Set<GroupRecord>();
    /// <summary>Gets the nodes table.</summary>
    public DbSet<NodeRecord> Nodes => Set<NodeRecord>();
    /// <summary>Gets the node values (tags and identity PSKs) table.</summary>
    public DbSet<NodeValueRecord> NodeValues => Set<NodeValueRecord>();
    /// <summary>Gets the cached Outline access keys table.</summary>
    public DbSet<OutlineKeyRecord> OutlineKeys => Set<OutlineKeyRecord>();
    /// <summary>Gets the cached Outline data usage table.</summary>
    public DbSet<OutlineUsageRecord> OutlineUsage => Set<OutlineUsageRecord>();
    /// <summary>Gets the SSMv1 group traffic samples table.</summary>
    public DbSet<SsmTrafficSampleRecord> SsmTrafficSamples => Set<SsmTrafficSampleRecord>();
    /// <summary>Gets the SSMv1 per-user traffic samples table.</summary>
    public DbSet<SsmUserTrafficSampleRecord> SsmUserTrafficSamples => Set<SsmUserTrafficSampleRecord>();
    /// <summary>Gets the singleton application settings table.</summary>
    public DbSet<SettingsRecord> Settings => Set<SettingsRecord>();
    /// <summary>Gets the Telegram bot user associations table.</summary>
    public DbSet<BotAssociationRecord> BotAssociations => Set<BotAssociationRecord>();
    /// <summary>Gets the management API tokens table.</summary>
    public DbSet<ManagementTokenRecord> ManagementTokens => Set<ManagementTokenRecord>();
    /// <summary>Gets the connectivity probes table.</summary>
    public DbSet<ProbeRecord> Probes => Set<ProbeRecord>();
    /// <summary>Gets the probe runs table.</summary>
    public DbSet<ProbeRunRecord> ProbeRuns => Set<ProbeRunRecord>();
    /// <summary>Gets the per-node probe results table.</summary>
    public DbSet<ProbeResultRecord> ProbeResults => Set<ProbeResultRecord>();
    /// <summary>Gets the latest per-node probe states table.</summary>
    public DbSet<ProbeNodeStateRecord> ProbeNodeStates => Set<ProbeNodeStateRecord>();

    /// <summary>Gets the automatic tag rules.</summary>
    public DbSet<TagRuleRecord> TagRules => Set<TagRuleRecord>();
    /// <summary>Gets the probes referenced by automatic tag rules.</summary>
    public DbSet<TagRuleConditionRecord> TagRuleConditions => Set<TagRuleConditionRecord>();

    /// <summary>Configures model-wide value conventions for the storage context.</summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UnixTimeSecondsConverter>();
    }

    /// <summary>Configures entity keys, indexes, relationships, and constraints for the SQLite schema.</summary>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RevisionRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<RevisionRecord>().Property(x => x.Id).ValueGeneratedNever();

        modelBuilder.Entity<UserRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<UserRecord>().Property(x => x.Id).ValueGeneratedOnAdd().Metadata.SetValueGenerationStrategy(SqliteValueGenerationStrategy.None);
        modelBuilder.Entity<UserRecord>().HasIndex(x => x.Name).IsUnique();
        modelBuilder.Entity<UserRecord>().HasIndex(x => x.DeliverySecret);
        modelBuilder.Entity<UserRecord>().ToTable(t => t.HasCheckConstraint("CK_Users_NonNegative", "DataLimitInBytes >= 0 AND PerGroupDataLimitInBytes >= 0"));

        modelBuilder.Entity<MembershipRecord>().HasKey(x => new { x.UserId, x.GroupId });
        modelBuilder.Entity<MembershipRecord>().HasIndex(x => new { x.GroupId, x.RemoteUserName }).IsUnique();
        modelBuilder.Entity<MembershipRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MembershipRecord>().HasOne<GroupRecord>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MembershipRecord>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_Memberships_NonNegative", "DataLimitInBytes >= 0");
            t.HasCheckConstraint("CK_Memberships_RemoteUserName", "length(RemoteUserName) > 0");
        });

        modelBuilder.Entity<GroupRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<GroupRecord>().Property(x => x.Id).ValueGeneratedOnAdd().Metadata.SetValueGenerationStrategy(SqliteValueGenerationStrategy.None);
        modelBuilder.Entity<GroupRecord>().HasIndex(x => x.Name).IsUnique();
        modelBuilder.Entity<GroupRecord>().HasIndex(x => x.OwnerUserId);
        modelBuilder.Entity<GroupRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<GroupRecord>().ToTable(t => t.HasCheckConstraint("CK_Groups_NonNegative", "DataLimitInBytes >= 0 AND PerUserDataLimitInBytes >= 0 AND (OutlineAccessKeyDataLimit IS NULL OR OutlineAccessKeyDataLimit >= 0)"));

        modelBuilder.Entity<NodeRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<NodeRecord>().Property(x => x.Id).ValueGeneratedOnAdd().Metadata.SetValueGenerationStrategy(SqliteValueGenerationStrategy.None);
        modelBuilder.Entity<NodeRecord>().HasIndex(x => new { x.GroupId, x.Name }).IsUnique();
        modelBuilder.Entity<NodeRecord>().Property(x => x.TcpFastOpen).HasDefaultValue(false);
        modelBuilder.Entity<NodeRecord>().HasIndex(x => x.Uuid).IsUnique();
        modelBuilder.Entity<NodeRecord>().HasIndex(x => x.OwnerUserId);
        modelBuilder.Entity<NodeRecord>().ToTable(t => t.HasCheckConstraint("CK_Nodes_EndpointVersion", "typeof(EndpointVersion) = 'integer' AND EndpointVersion >= 0"));
        modelBuilder.Entity<NodeRecord>().HasOne<GroupRecord>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<NodeRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<NodeValueRecord>().HasKey(x => new { x.NodeId, x.IsIdentityPsk, x.Position });
        modelBuilder.Entity<NodeValueRecord>().HasOne<NodeRecord>().WithMany(x => x.Values).HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<OutlineKeyRecord>().HasKey(x => new { x.GroupId, x.Position });
        modelBuilder.Entity<OutlineKeyRecord>().Property(x => x.Id).IsRequired();
        modelBuilder.Entity<OutlineKeyRecord>().HasOne<GroupRecord>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<OutlineKeyRecord>().ToTable(t => t.HasCheckConstraint("CK_OutlineKeys_NonNegative", "DataLimit IS NULL OR DataLimit >= 0"));

        modelBuilder.Entity<OutlineUsageRecord>().HasKey(x => new { x.GroupId, x.KeyId });
        modelBuilder.Entity<OutlineUsageRecord>().HasOne<GroupRecord>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<OutlineUsageRecord>().ToTable(t => t.HasCheckConstraint("CK_OutlineUsage_NonNegative", "Bytes >= 0"));

        modelBuilder.Entity<SsmTrafficSampleRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<SsmTrafficSampleRecord>().Property(x => x.Id).ValueGeneratedOnAdd().Metadata.SetValueGenerationStrategy(SqliteValueGenerationStrategy.None);
        modelBuilder.Entity<SsmTrafficSampleRecord>().HasIndex(x => new { x.GroupId, x.CollectedAt });
        modelBuilder.Entity<SsmTrafficSampleRecord>().HasOne<GroupRecord>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SsmTrafficSampleRecord>().ToTable(t => t.HasCheckConstraint("CK_SsmTrafficSamples_NonNegative", "DownlinkPackets >= 0 AND DownlinkBytes >= 0 AND UplinkPackets >= 0 AND UplinkBytes >= 0 AND TcpSessions >= 0 AND UdpSessions >= 0"));

        modelBuilder.Entity<SsmUserTrafficSampleRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().Property(x => x.Id).ValueGeneratedOnAdd().Metadata.SetValueGenerationStrategy(SqliteValueGenerationStrategy.None);
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().HasIndex(x => x.SampleId);
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().HasIndex(x => x.UserId);
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().HasOne(x => x.Sample).WithMany(x => x.Users).HasForeignKey(x => x.SampleId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_SsmUserTrafficSamples_UserIdentity", "UserId IS NOT NULL OR UserName IS NOT NULL");
            t.HasCheckConstraint("CK_SsmUserTrafficSamples_NonNegative", "DownlinkPackets >= 0 AND DownlinkBytes >= 0 AND UplinkPackets >= 0 AND UplinkBytes >= 0 AND TcpSessions >= 0 AND UdpSessions >= 0");
        });

        modelBuilder.Entity<SettingsRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<SettingsRecord>().Property(x => x.Id).ValueGeneratedNever();
        modelBuilder.Entity<SettingsRecord>().ToTable(t => t.HasCheckConstraint("CK_Settings_PositiveConcurrency", "ApiRequestConcurrency > 0"));

        modelBuilder.Entity<BotAssociationRecord>().HasKey(x => x.TelegramUserId);
        modelBuilder.Entity<BotAssociationRecord>().Property(x => x.TelegramUserId).ValueGeneratedNever();
        modelBuilder.Entity<BotAssociationRecord>().HasIndex(x => x.UserId);
        modelBuilder.Entity<BotAssociationRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<ManagementTokenRecord>().HasKey(x => new { x.UserId, x.Name });
        modelBuilder.Entity<ManagementTokenRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ManagementTokenRecord>().HasIndex(x => x.Hash).IsUnique();
        modelBuilder.Entity<ManagementTokenRecord>().ToTable(t => t.HasCheckConstraint("CK_ManagementTokens_Hash", "length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'"));

        modelBuilder.Entity<ProbeRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<ProbeRecord>().Property(x => x.Id).ValueGeneratedOnAdd().Metadata.SetValueGenerationStrategy(SqliteValueGenerationStrategy.None);
        // The matching sentinel makes EF Core write every other value, including an invalid 0.
        modelBuilder.Entity<ProbeRecord>().Property(x => x.DownConsecutiveFailures)
            .HasDefaultValue(ProbeRecord.DefaultDownConsecutiveFailures).HasSentinel(ProbeRecord.DefaultDownConsecutiveFailures);
        modelBuilder.Entity<ProbeRecord>().HasIndex(x => x.Name).IsUnique();
        modelBuilder.Entity<ProbeRecord>().HasIndex(x => x.TokenHash).IsUnique();
        modelBuilder.Entity<ProbeRecord>().HasIndex(x => x.OwnerUserId);
        modelBuilder.Entity<ProbeRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ProbeRecord>().ToTable(t => AddChecks(t, ProbeChecks.Probes));

        modelBuilder.Entity<ProbeRunRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<ProbeRunRecord>().Property(x => x.Id).ValueGeneratedOnAdd().Metadata.SetValueGenerationStrategy(SqliteValueGenerationStrategy.None);
        modelBuilder.Entity<ProbeRunRecord>().HasIndex(x => new { x.ProbeId, x.StartedAt });
        modelBuilder.Entity<ProbeRunRecord>().HasIndex(x => x.StartedAt);
        modelBuilder.Entity<ProbeRunRecord>().HasOne<ProbeRecord>().WithMany().HasForeignKey(x => x.ProbeId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ProbeRunRecord>().ToTable(t => AddChecks(t, ProbeChecks.ProbeRuns));

        modelBuilder.Entity<ProbeResultRecord>().HasKey(x => new { x.RunId, x.NodeId });
        modelBuilder.Entity<ProbeResultRecord>().HasIndex(x => new { x.NodeId, x.RunId });
        modelBuilder.Entity<ProbeResultRecord>().HasOne<ProbeRunRecord>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ProbeResultRecord>().HasOne<NodeRecord>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ProbeResultRecord>().ToTable(t => AddChecks(t, ProbeChecks.ProbeResults));

        modelBuilder.Entity<ProbeNodeStateRecord>().HasKey(x => new { x.ProbeId, x.NodeId });
        modelBuilder.Entity<ProbeNodeStateRecord>().HasIndex(x => x.NodeId);
        modelBuilder.Entity<ProbeNodeStateRecord>().HasOne<ProbeRecord>().WithMany().HasForeignKey(x => x.ProbeId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ProbeNodeStateRecord>().HasOne<NodeRecord>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ProbeNodeStateRecord>().ToTable(t => AddChecks(t, ProbeChecks.ProbeNodeStates));

        modelBuilder.Entity<TagRuleRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<TagRuleRecord>().Property(x => x.Id).ValueGeneratedOnAdd().Metadata.SetValueGenerationStrategy(SqliteValueGenerationStrategy.None);
        modelBuilder.Entity<TagRuleRecord>().HasIndex(x => x.Tag);
        modelBuilder.Entity<TagRuleRecord>().ToTable(t => AddChecks(t, ProbeChecks.TagRules));

        modelBuilder.Entity<TagRuleConditionRecord>().HasKey(x => new { x.RuleId, x.Kind, x.ProbeId });
        modelBuilder.Entity<TagRuleConditionRecord>().HasIndex(x => x.ProbeId);
        modelBuilder.Entity<TagRuleConditionRecord>().HasOne<TagRuleRecord>().WithMany(x => x.Conditions).HasForeignKey(x => x.RuleId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<TagRuleConditionRecord>().HasOne<ProbeRecord>().WithMany().HasForeignKey(x => x.ProbeId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<TagRuleConditionRecord>().ToTable(t => AddChecks(t, ProbeChecks.TagRuleConditions));
    }

    private static void AddChecks(TableBuilder table, (string Name, string Sql)[] checks)
    {
        foreach (var (name, sql) in checks)
            table.HasCheckConstraint(name, sql);
    }
}

/// <summary>Defines the CHECK constraints of the probe tables. Opening a database compares them with its stored schema.</summary>
internal static class ProbeChecks
{
    public static readonly (string Name, string Sql)[] TagRules =
    [
        ("CK_TagRules_Tag", "typeof(Tag) = 'text' AND length(Tag) BETWEEN 1 AND 512 AND instr(Tag, char(0)) = 0 AND trim(Tag) <> ''"),
    ];

    public static readonly (string Name, string Sql)[] TagRuleConditions =
    [
        ("CK_TagRuleConditions_Kind", "typeof(Kind) = 'integer' AND Kind IN (0, 1, 2, 3)"),
    ];

    public static readonly (string Name, string Sql)[] Probes =
    [
        ("CK_Probes_CreatedAt", IsTime("CreatedAt")),
        ("CK_Probes_DownConsecutiveFailures", "typeof(DownConsecutiveFailures) = 'integer' AND DownConsecutiveFailures BETWEEN 1 AND 100"),
        ("CK_Probes_TokenHash", IsHash("TokenHash")),
    ];

    public static readonly (string Name, string Sql)[] ProbeRuns =
    [
        ("CK_ProbeRuns_AddressFamily", "IPv4 IN (0, 1) AND IPv6 IN (0, 1) AND (IPv4 = 1 OR IPv6 = 1)"),
        ("CK_ProbeRuns_CompletedAt", $"CompletedAt IS NULL OR ({IsTime("CompletedAt")} AND CompletedAt >= StartedAt)"),
        ("CK_ProbeRuns_StartedAt", IsTime("StartedAt")),
    ];

    public static readonly (string Name, string Sql)[] ProbeResults =
    [
        ("CK_ProbeResults_Tcp", HasLatencyOnlyOnSuccess("TcpOutcome", "TcpLatencyMs")),
        ("CK_ProbeResults_Udp", HasLatencyOnlyOnSuccess("UdpOutcome", "UdpLatencyMs")),
    ];

    public static readonly (string Name, string Sql)[] ProbeNodeStates =
    [
        ("CK_ProbeNodeStates_ConsecutiveFailures", "typeof(ConsecutiveFailures) = 'integer' AND ConsecutiveFailures BETWEEN 0 AND 2147483647"),
        ("CK_ProbeNodeStates_CredentialHash", IsHash("CredentialHash")),
        ("CK_ProbeNodeStates_EndpointVersion", "typeof(EndpointVersion) = 'integer' AND EndpointVersion >= 0"),
        ("CK_ProbeNodeStates_LastObservedAt", IsTime("LastObservedAt")),
        ("CK_ProbeNodeStates_LastSuccessAt", $"LastSuccessAt IS NULL OR ({IsTime("LastSuccessAt")})"),
        ("CK_ProbeNodeStates_LastTcp", HasLatencyOnlyOnSuccess("LastTcpOutcome", "LastTcpLatencyMs")),
        ("CK_ProbeNodeStates_LastUdp", HasLatencyOnlyOnSuccess("LastUdpOutcome", "LastUdpLatencyMs")),
    ];

    // INTEGER columns also store text, real, and blob values, so check the storage class as well as the range.
    // The upper bound is the last second that DateTimeOffset can represent.
    private static string IsTime(string column) => $"typeof({column}) = 'integer' AND {column} BETWEEN 0 AND 253402300799";

    // length() stops at the first NUL character of a text value, unlike the length of its bytes.
    private static string IsHash(string column) =>
        $"typeof({column}) = 'text' AND length({column}) = 64 AND length(CAST({column} AS BLOB)) = 64 AND {column} NOT GLOB '*[^0-9a-f]*'";

    // SQLite accepts a CHECK that evaluates to NULL, so test the nullable latency explicitly.
    private static string HasLatencyOnlyOnSuccess(string outcome, string latency) =>
        $"typeof({outcome}) = 'integer' AND (({outcome} = 0 AND {latency} IS NOT NULL AND typeof({latency}) = 'integer' AND {latency} BETWEEN 0 AND 2147483647) "
        + $"OR ({outcome} IN (1, 2, 3, 4, 5) AND {latency} IS NULL))";
}

/// <summary>Converts <see cref="DateTimeOffset"/> values to and from Unix epoch seconds for SQLite INTEGER storage.</summary>
public sealed class UnixTimeSecondsConverter() : ValueConverter<DateTimeOffset, long>(
    value => value.ToUnixTimeSeconds(),
    value => DateTimeOffset.FromUnixTimeSeconds(value));
