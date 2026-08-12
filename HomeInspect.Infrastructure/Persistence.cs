using HomeInspect.Application;
using HomeInspect.Domain;
using Microsoft.EntityFrameworkCore;
using Minio;
using Minio.DataModel.Args;

namespace HomeInspect.Infrastructure;

public static class DatabaseSchema
{
    public static async Task InitializeAsync(AppDbContext db, CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);
        if (db.Database.ProviderName?.Contains("MySql", StringComparison.OrdinalIgnoreCase) != true)
            return;

        // Existing deployments were created with EnsureCreated and have no migration history.
        // Add the cleanup outbox idempotently instead of running an initial migration that
        // would attempt to recreate (and potentially damage) the existing schema.
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS `DeletionCleanups` (
                `Id` char(36) COLLATE ascii_general_ci NOT NULL,
                `CreatedAtUtc` datetime(6) NOT NULL,
                `InspectionId` char(36) COLLATE ascii_general_ci NOT NULL,
                `ObjectKeysJson` longtext NOT NULL,
                `NextAttemptAtUtc` datetime(6) NOT NULL,
                `LeaseExpiresAtUtc` datetime(6) NULL,
                `LeaseId` char(36) COLLATE ascii_general_ci NULL,
                `Attempts` int NOT NULL,
                `LastAttemptAtUtc` datetime(6) NULL,
                `DeadLetteredAtUtc` datetime(6) NULL,
                `Error` longtext NULL,
                CONSTRAINT `PK_DeletionCleanups` PRIMARY KEY (`Id`)
            ) CHARACTER SET=utf8mb4;
            """,
            ct
        );
        await db.Database.ExecuteSqlRawAsync(
            """
            ALTER TABLE `InspectionSet`
                ADD COLUMN IF NOT EXISTS `ProcessingStartedAtUtc` datetime(6) NULL;
            ALTER TABLE `RefreshTokenSet`
                ADD COLUMN IF NOT EXISTS `FamilyId` char(36) COLLATE ascii_general_ci NULL;
            UPDATE `RefreshTokenSet` SET `FamilyId` = `Id` WHERE `FamilyId` IS NULL;
            ALTER TABLE `RefreshTokenSet`
                MODIFY COLUMN `FamilyId` char(36) COLLATE ascii_general_ci NOT NULL;
            ALTER TABLE `Outbox`
                ADD COLUMN IF NOT EXISTS `NextAttemptAtUtc` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
                ADD COLUMN IF NOT EXISTS `LeaseExpiresAtUtc` datetime(6) NULL,
                ADD COLUMN IF NOT EXISTS `LeaseId` char(36) COLLATE ascii_general_ci NULL,
                ADD COLUMN IF NOT EXISTS `Attempts` int NOT NULL DEFAULT 0,
                ADD COLUMN IF NOT EXISTS `DeadLetteredAtUtc` datetime(6) NULL;
            ALTER TABLE `DeletionCleanups`
                ADD COLUMN IF NOT EXISTS `NextAttemptAtUtc` datetime(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6),
                ADD COLUMN IF NOT EXISTS `LeaseExpiresAtUtc` datetime(6) NULL,
                ADD COLUMN IF NOT EXISTS `LeaseId` char(36) COLLATE ascii_general_ci NULL,
                ADD COLUMN IF NOT EXISTS `DeadLetteredAtUtc` datetime(6) NULL;
            """,
            ct
        );
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE INDEX IF NOT EXISTS `IX_RefreshTokenSet_FamilyId_RevokedAtUtc` ON `RefreshTokenSet` (`FamilyId`, `RevokedAtUtc`);
            CREATE INDEX IF NOT EXISTS `IX_Outbox_ProcessedAtUtc_DeadLetteredAtUtc_NextAttemptAtUtc` ON `Outbox` (`ProcessedAtUtc`, `DeadLetteredAtUtc`, `NextAttemptAtUtc`);
            CREATE INDEX IF NOT EXISTS `IX_Outbox_LeaseExpiresAtUtc` ON `Outbox` (`LeaseExpiresAtUtc`);
            CREATE INDEX IF NOT EXISTS `IX_DeletionCleanups_DeadLetteredAtUtc_NextAttemptAtUtc` ON `DeletionCleanups` (`DeadLetteredAtUtc`, `NextAttemptAtUtc`);
            CREATE INDEX IF NOT EXISTS `IX_DeletionCleanups_LeaseExpiresAtUtc` ON `DeletionCleanups` (`LeaseExpiresAtUtc`);
            CREATE INDEX IF NOT EXISTS `IX_InspectionSet_Status_ProcessingStartedAtUtc` ON `InspectionSet` (`Status`, `ProcessingStartedAtUtc`);
            """,
            ct
        );
    }
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : DbContext(options),
        IAppDbContext
{
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<Property> PropertySet => Set<Property>();
    public DbSet<Room> RoomSet => Set<Room>();
    public DbSet<Inspection> InspectionSet => Set<Inspection>();
    public DbSet<RefreshToken> RefreshTokenSet => Set<RefreshToken>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<DeletionCleanup> DeletionCleanups => Set<DeletionCleanup>();
    public IQueryable<Property> Properties => PropertySet;
    public IQueryable<Room> Rooms => RoomSet;
    public IQueryable<Inspection> Inspections => InspectionSet;
    public IQueryable<RefreshToken> RefreshTokens => RefreshTokenSet;

    void IAppDbContext.Add<T>(T entity) => Set<T>().Add(entity);

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AppUser>().HasIndex(x => x.Email).IsUnique();
        b.Entity<RefreshToken>().HasIndex(x => x.TokenHash).IsUnique();
        b.Entity<RefreshToken>().HasIndex(x => new { x.FamilyId, x.RevokedAtUtc });
        b.Entity<OutboxMessage>().HasIndex(x => new { x.ProcessedAtUtc, x.DeadLetteredAtUtc, x.NextAttemptAtUtc });
        b.Entity<OutboxMessage>().HasIndex(x => x.LeaseExpiresAtUtc);
        b.Entity<Property>()
            .HasOne(x => x.Owner)
            .WithMany(x => x.Properties)
            .HasForeignKey(x => x.OwnerId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<Room>()
            .HasOne(x => x.Property)
            .WithMany(x => x.Rooms)
            .HasForeignKey(x => x.PropertyId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<Inspection>()
            .HasOne(x => x.Room)
            .WithMany(x => x.Inspections)
            .HasForeignKey(x => x.RoomId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<InspectionImage>()
            .HasOne(x => x.Inspection)
            .WithMany(x => x.Images)
            .HasForeignKey(x => x.InspectionId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<InspectionImage>().HasIndex(x => new { x.InspectionId, x.Sha256 }).IsUnique();
        b.Entity<Finding>()
            .HasOne(x => x.Inspection)
            .WithMany(x => x.Findings)
            .HasForeignKey(x => x.InspectionId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<DeletionCleanup>().HasIndex(x => new { x.DeadLetteredAtUtc, x.NextAttemptAtUtc });
        b.Entity<DeletionCleanup>().HasIndex(x => x.LeaseExpiresAtUtc);
        b.Entity<Inspection>().HasIndex(x => new { x.Status, x.ProcessingStartedAtUtc });
    }
}
