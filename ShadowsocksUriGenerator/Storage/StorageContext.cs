using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System.Globalization;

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
        configurationBuilder.Properties<ulong>().HaveConversion<UnsignedLongConverter>();
    }

    /// <summary>Configures entity keys, indexes, relationships, and constraints for the SQLite schema.</summary>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RevisionRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<UserRecord>().HasKey(x => x.Name);
        modelBuilder.Entity<UserRecord>().HasAlternateKey(x => x.Id);
        modelBuilder.Entity<UserRecord>().HasIndex(x => x.DeliverySecret);
        modelBuilder.Entity<MembershipRecord>().HasKey(x => new { x.UserName, x.GroupId });
        modelBuilder.Entity<MembershipRecord>().HasIndex(x => x.GroupId);
        modelBuilder.Entity<MembershipRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.UserName).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<MembershipRecord>().HasOne<GroupRecord>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<GroupRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<GroupRecord>().HasIndex(x => x.Name).IsUnique();
        modelBuilder.Entity<GroupRecord>().HasIndex(x => x.OwnerUserId);
        modelBuilder.Entity<GroupRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.OwnerUserId).HasPrincipalKey(x => x.Id).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<NodeRecord>().HasKey(x => new { x.GroupId, x.Name });
        modelBuilder.Entity<NodeRecord>().HasIndex(x => x.Uuid);
        modelBuilder.Entity<NodeRecord>().HasIndex(x => x.OwnerUserId);
        modelBuilder.Entity<NodeRecord>().HasOne<GroupRecord>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<NodeRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.OwnerUserId).HasPrincipalKey(x => x.Id).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<NodeValueRecord>().HasKey(x => new { x.GroupId, x.NodeName, x.IsIdentityPsk, x.Position });
        modelBuilder.Entity<NodeValueRecord>().HasOne<NodeRecord>().WithMany().HasForeignKey(x => new { x.GroupId, x.NodeName }).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<OutlineKeyRecord>().HasKey(x => new { x.GroupId, x.Position });
        modelBuilder.Entity<OutlineKeyRecord>().HasOne<GroupRecord>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<OutlineUsageRecord>().HasKey(x => new { x.GroupId, x.KeyId });
        modelBuilder.Entity<OutlineUsageRecord>().HasOne<GroupRecord>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SsmTrafficSampleRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<SsmTrafficSampleRecord>().HasIndex(x => new { x.GroupId, x.CollectedAtUnixTimeMilliseconds });
        modelBuilder.Entity<SsmTrafficSampleRecord>().HasOne<GroupRecord>().WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().HasIndex(x => new { x.SampleId, x.UserName });
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().HasIndex(x => x.UserId);
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().HasOne(x => x.Sample).WithMany(x => x.Users).HasForeignKey(x => x.SampleId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<SsmUserTrafficSampleRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.UserId).HasPrincipalKey(x => x.Id).OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<SettingsRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<BotAssociationRecord>().HasKey(x => x.TelegramUserId);
        modelBuilder.Entity<BotAssociationRecord>().HasIndex(x => x.UserId);
        modelBuilder.Entity<BotAssociationRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.UserId).HasPrincipalKey(x => x.Id).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ManagementTokenRecord>().HasKey(x => new { x.UserId, x.Name });
        modelBuilder.Entity<ManagementTokenRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.UserId).HasPrincipalKey(x => x.Id).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ManagementTokenRecord>().HasIndex(x => x.Hash).IsUnique();
        modelBuilder.Entity<ManagementTokenRecord>().ToTable(t => t.HasCheckConstraint("CK_ManagementTokens_Hash", "length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'"));
    }
}

/// <summary>Converts <see cref="ulong"/> values to and from invariant decimal strings for SQLite storage.</summary>
public sealed class UnsignedLongConverter() : ValueConverter<ulong, string>(
    value => value.ToString(CultureInfo.InvariantCulture),
    value => ulong.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture));
