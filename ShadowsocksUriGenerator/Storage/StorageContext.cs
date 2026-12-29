using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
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
    }
}

/// <summary>Converts <see cref="DateTimeOffset"/> values to and from Unix epoch seconds for SQLite INTEGER storage.</summary>
public sealed class UnixTimeSecondsConverter() : ValueConverter<DateTimeOffset, long>(
    value => value.ToUnixTimeSeconds(),
    value => DateTimeOffset.FromUnixTimeSeconds(value));
