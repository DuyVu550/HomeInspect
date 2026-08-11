using HomeInspect.Application;
using HomeInspect.Domain;
using Microsoft.EntityFrameworkCore;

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
                `Attempts` int NOT NULL,
                `LastAttemptAtUtc` datetime(6) NULL,
                `Error` longtext NULL,
                CONSTRAINT `PK_DeletionCleanups` PRIMARY KEY (`Id`)
            ) CHARACTER SET=utf8mb4;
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
        b.Entity<DeletionCleanup>().HasIndex(x => x.CreatedAtUtc);
    }
}
