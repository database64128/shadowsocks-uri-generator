using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System.Globalization;

namespace ShadowsocksUriGenerator.Storage;

public sealed class StorageContext(DbContextOptions<StorageContext> options) : DbContext(options)
{
    public DbSet<RevisionRecord> Revisions => Set<RevisionRecord>();
    public DbSet<UserRecord> Users => Set<UserRecord>();
    public DbSet<MembershipRecord> Memberships => Set<MembershipRecord>();
    public DbSet<GroupRecord> Groups => Set<GroupRecord>();
    public DbSet<NodeRecord> Nodes => Set<NodeRecord>();
    public DbSet<NodeValueRecord> NodeValues => Set<NodeValueRecord>();
    public DbSet<OutlineKeyRecord> OutlineKeys => Set<OutlineKeyRecord>();
    public DbSet<OutlineUsageRecord> OutlineUsage => Set<OutlineUsageRecord>();
    public DbSet<SsmTrafficSampleRecord> SsmTrafficSamples => Set<SsmTrafficSampleRecord>();
    public DbSet<SsmUserTrafficSampleRecord> SsmUserTrafficSamples => Set<SsmUserTrafficSampleRecord>();
    public DbSet<SettingsRecord> Settings => Set<SettingsRecord>();
    public DbSet<BotSettingsRecord> BotSettings => Set<BotSettingsRecord>();
    public DbSet<BotAssociationRecord> BotAssociations => Set<BotAssociationRecord>();
    public DbSet<ManagementTokenRecord> ManagementTokens => Set<ManagementTokenRecord>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<ulong>().HaveConversion<UnsignedLongConverter>();
    }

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
        modelBuilder.Entity<BotSettingsRecord>().HasKey(x => x.Id);
        modelBuilder.Entity<BotAssociationRecord>().HasKey(x => x.TelegramUserId);
        modelBuilder.Entity<BotAssociationRecord>().HasIndex(x => x.UserId);
        modelBuilder.Entity<BotAssociationRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.UserId).HasPrincipalKey(x => x.Id).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ManagementTokenRecord>().HasKey(x => new { x.UserId, x.Name });
        modelBuilder.Entity<ManagementTokenRecord>().HasOne<UserRecord>().WithMany().HasForeignKey(x => x.UserId).HasPrincipalKey(x => x.Id).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ManagementTokenRecord>().HasIndex(x => x.Hash).IsUnique();
        modelBuilder.Entity<ManagementTokenRecord>().ToTable(t => t.HasCheckConstraint("CK_ManagementTokens_Hash", "length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'"));
    }
}

public sealed class UnsignedLongConverter() : ValueConverter<ulong, string>(
    value => value.ToString(CultureInfo.InvariantCulture),
    value => ulong.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture));
