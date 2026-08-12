using System.Security.Claims;
using FluentAssertions;
using HomeInspect.API.Controllers;
using HomeInspect.Application;
using HomeInspect.Domain;
using HomeInspect.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HomeInspect.Tests;

public sealed class PropertyDeletionTests : IDisposable
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly AppDbContext db;
    private readonly Guid ownerId = Guid.NewGuid();

    public PropertyDeletionTests()
    {
        connection.Open();
        db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options
        );
        db.Database.EnsureCreated();
    }

    [Fact]
    public async Task Delete_property_cascades_and_commits_cleanup_with_object_keys()
    {
        var (property, _, inspection) = SeedAggregate(InspectionStatus.Completed, "owner/image.jpg");

        var result = await Controller(ownerId).Delete(property.Id, default);

        result.Should().BeOfType<NoContentResult>();
        (await db.PropertySet.CountAsync()).Should().Be(0);
        (await db.RoomSet.CountAsync()).Should().Be(0);
        (await db.InspectionSet.CountAsync()).Should().Be(0);
        (await db.Set<InspectionImage>().CountAsync()).Should().Be(0);
        (await db.Set<Finding>().CountAsync()).Should().Be(0);
        var cleanup = await db.DeletionCleanups.SingleAsync();
        cleanup.InspectionId.Should().Be(inspection.Id);
        cleanup.ObjectKeysJson.Should().Contain("owner/image.jpg");
    }

    [Fact]
    public async Task Delete_property_owned_by_another_user_returns_not_found()
    {
        var (property, _, _) = SeedAggregate(InspectionStatus.Draft);

        var result = await Controller(Guid.NewGuid()).Delete(property.Id, default);

        result.Should().BeOfType<NotFoundResult>();
        (await db.PropertySet.CountAsync()).Should().Be(1);
        (await db.DeletionCleanups.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Delete_room_with_mismatched_property_returns_not_found()
    {
        var (_, room, _) = SeedAggregate(InspectionStatus.Draft);

        var result = await Controller(ownerId).DeleteRoom(Guid.NewGuid(), room.Id, default);

        result.Should().BeOfType<NotFoundResult>();
        (await db.RoomSet.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(InspectionStatus.Queued)]
    [InlineData(InspectionStatus.Processing)]
    public async Task Active_inspection_returns_conflict_without_deleting_anything(
        InspectionStatus status
    )
    {
        var (property, _, _) = SeedAggregate(status, "owner/image.jpg");

        var result = await Controller(ownerId).Delete(property.Id, default);

        result.Should().BeOfType<ConflictObjectResult>();
        (await db.PropertySet.CountAsync()).Should().Be(1);
        (await db.DeletionCleanups.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Delete_room_removes_only_the_requested_room()
    {
        var (property, room, _) = SeedAggregate(InspectionStatus.Failed);
        var sibling = new Room { Id = Guid.NewGuid(), PropertyId = property.Id, Name = "Kitchen" };
        db.Add(sibling);
        await db.SaveChangesAsync();

        var result = await Controller(ownerId).DeleteRoom(property.Id, room.Id, default);

        result.Should().BeOfType<NoContentResult>();
        (await db.PropertySet.CountAsync()).Should().Be(1);
        (await db.RoomSet.SingleAsync()).Id.Should().Be(sibling.Id);
        (await db.DeletionCleanups.CountAsync()).Should().Be(1);
    }

    private (Property Property, Room Room, Inspection Inspection) SeedAggregate(
        InspectionStatus status,
        string? objectKey = null
    )
    {
        var user = new AppUser { Id = ownerId, Email = $"{ownerId}@test.local" };
        var property = new Property
        {
            Id = Guid.NewGuid(),
            OwnerId = ownerId,
            Name = "Home",
            Address = "Address",
        };
        var room = new Room { Id = Guid.NewGuid(), PropertyId = property.Id, Name = "Bedroom" };
        var inspection = new Inspection
        {
            Id = Guid.NewGuid(),
            RoomId = room.Id,
            Status = status,
        };
        db.AddRange(user, property, room, inspection);
        if (objectKey is not null)
            db.Add(
                new InspectionImage
                {
                    Id = Guid.NewGuid(),
                    InspectionId = inspection.Id,
                    ObjectKey = objectKey,
                    ContentType = "image/jpeg",
                    Sha256 = Guid.NewGuid().ToString("N"),
                }
            );
        db.Add(
            new Finding
            {
                Id = Guid.NewGuid(),
                InspectionId = inspection.Id,
                Category = "General",
            }
        );
        db.SaveChanges();
        return (property, room, inspection);
    }

    private PropertiesController Controller(Guid userId)
    {
        var controller = new PropertiesController(db);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(
                    new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, userId.ToString())],
                        "test"
                    )
                ),
            },
        };
        return controller;
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
    }
}

public sealed class DeletionCleanupProcessorTests : IDisposable
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly ServiceProvider services;
    private readonly FakeStorage storage = new();
    private readonly FakeCache cache = new();

    public DeletionCleanupProcessorTests()
    {
        connection.Open();
        var collection = new ServiceCollection();
        collection.AddDbContext<AppDbContext>(x => x.UseSqlite(connection));
        collection.AddSingleton<IObjectStorage>(storage);
        collection.AddSingleton<IJobCache>(cache);
        services = collection.BuildServiceProvider();
        using var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task Cleanup_retries_failures_then_deletes_objects_cache_and_record_idempotently()
    {
        var inspectionId = Guid.NewGuid();
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DeletionCleanups.Add(
                new DeletionCleanup
                {
                    Id = Guid.NewGuid(),
                    InspectionId = inspectionId,
                    ObjectKeysJson = "[\"one.jpg\"]",
                }
            );
            await db.SaveChangesAsync();
        }
        var processor = new DeletionCleanupProcessor(
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DeletionCleanupProcessor>.Instance
        );
        storage.Fail = true;

        await processor.ProcessBatchAsync(default);
        using (var scope = services.CreateScope())
        {
            var retained = await scope.ServiceProvider
                .GetRequiredService<AppDbContext>()
                .DeletionCleanups.SingleAsync();
            retained.Attempts.Should().Be(1);
            retained.Error.Should().NotBeNullOrEmpty();
        }

        storage.Fail = false;
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var retained = await db.DeletionCleanups.SingleAsync();
            retained.NextAttemptAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        await processor.ProcessBatchAsync(default);
        await processor.ProcessBatchAsync(default);

        storage.Deleted.Should().Equal("one.jpg");
        cache.Deleted.Should().Equal(inspectionId);
        using var finalScope = services.CreateScope();
        (await finalScope.ServiceProvider.GetRequiredService<AppDbContext>().DeletionCleanups.CountAsync())
            .Should()
            .Be(0);
    }

    public void Dispose()
    {
        services.Dispose();
        connection.Dispose();
    }

    private sealed class FakeStorage : IObjectStorage
    {
        public bool Fail { get; set; }
        public List<string> Deleted { get; } = [];
        public Task PutAsync(string key, Stream data, string contentType, long size, CancellationToken ct) =>
            Task.CompletedTask;
        public Task<Stream> GetAsync(string key, CancellationToken ct) =>
            Task.FromResult<Stream>(new MemoryStream());
        public Task DeleteAsync(string key, CancellationToken ct)
        {
            if (Fail)
                throw new IOException("temporary storage failure");
            Deleted.Add(key);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCache : IJobCache
    {
        public List<Guid> Deleted { get; } = [];
        public Task SetAsync(Guid id, string status, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task DeleteAsync(Guid id, CancellationToken ct)
        {
            Deleted.Add(id);
            return Task.CompletedTask;
        }
    }
}
