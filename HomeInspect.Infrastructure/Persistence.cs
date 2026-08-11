using HomeInspect.Application;
using HomeInspect.Domain;
using Microsoft.EntityFrameworkCore;

namespace HomeInspect.Infrastructure;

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
            .HasForeignKey(x => x.OwnerId);
        b.Entity<Room>()
            .HasOne(x => x.Property)
            .WithMany(x => x.Rooms)
            .HasForeignKey(x => x.PropertyId);
        b.Entity<Inspection>()
            .HasOne(x => x.Room)
            .WithMany(x => x.Inspections)
            .HasForeignKey(x => x.RoomId);
        b.Entity<InspectionImage>()
            .HasOne(x => x.Inspection)
            .WithMany(x => x.Images)
            .HasForeignKey(x => x.InspectionId);
        b.Entity<InspectionImage>().HasIndex(x => new { x.InspectionId, x.Sha256 }).IsUnique();
        b.Entity<Finding>()
            .HasOne(x => x.Inspection)
            .WithMany(x => x.Findings)
            .HasForeignKey(x => x.InspectionId);
    }
}
