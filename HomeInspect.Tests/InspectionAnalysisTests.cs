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

namespace HomeInspect.Tests;

public sealed class InspectionAnalysisTests : IDisposable
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly AppDbContext db;
    private readonly Guid ownerId = Guid.NewGuid();
    private readonly RecordingJobCache cache = new();

    public InspectionAnalysisTests()
    {
        connection.Open();
        db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
    }

    [Fact]
    public async Task Failed_inspection_can_be_queued_again()
    {
        var inspection = Seed(InspectionStatus.Failed, withImage: true);
        inspection.Error = "Previous Gemini error";
        inspection.CompletedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();

        var result = await Controller().Analyze(inspection.Id, default);

        result.Should().BeOfType<AcceptedResult>();
        inspection.Status.Should().Be(InspectionStatus.Queued);
        inspection.Error.Should().BeNull();
        inspection.CompletedAtUtc.Should().BeNull();
        (await db.Outbox.CountAsync()).Should().Be(1);
        cache.Status.Should().Be("queued");
    }

    [Theory]
    [InlineData(InspectionStatus.Queued)]
    [InlineData(InspectionStatus.Processing)]
    [InlineData(InspectionStatus.Completed)]
    public async Task Active_or_completed_inspection_cannot_be_queued(InspectionStatus status)
    {
        var inspection = Seed(status, withImage: true);
        await db.SaveChangesAsync();

        var result = await Controller().Analyze(inspection.Id, default);

        result.Should().BeOfType<ConflictObjectResult>();
        (await db.Outbox.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Inspection_without_images_cannot_be_queued()
    {
        var inspection = Seed(InspectionStatus.Failed, withImage: false);
        await db.SaveChangesAsync();

        var result = await Controller().Analyze(inspection.Id, default);

        result.Should().BeOfType<BadRequestObjectResult>();
    }

    private Inspection Seed(InspectionStatus status, bool withImage)
    {
        var user = new AppUser { Id = ownerId, Email = $"{Guid.NewGuid()}@example.test" };
        var property = new Property { Id = Guid.NewGuid(), OwnerId = ownerId, Owner = user, Name = "Nhà" };
        var room = new Room { Id = Guid.NewGuid(), Property = property, PropertyId = property.Id, Name = "Phòng" };
        var inspection = new Inspection { Id = Guid.NewGuid(), Room = room, RoomId = room.Id, Status = status };
        if (withImage)
            inspection.Images.Add(new InspectionImage { Id = Guid.NewGuid(), Inspection = inspection, ObjectKey = "owner/image.jpg", ContentType = "image/jpeg", Size = 3, Sha256 = "hash" });
        db.Add(inspection);
        return inspection;
    }

    private InspectionsController Controller()
    {
        var controller = new InspectionsController(db, new UnusedStorage(), cache);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, ownerId.ToString())], "test")),
            },
        };
        return controller;
    }

    public void Dispose()
    {
        db.Dispose();
        connection.Dispose();
    }

    private sealed class RecordingJobCache : IJobCache
    {
        public string? Status { get; private set; }
        public Task SetAsync(Guid id, string status, CancellationToken ct) { Status = status; return Task.CompletedTask; }
        public Task<string?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Status);
        public Task DeleteAsync(Guid id, CancellationToken ct) { Status = null; return Task.CompletedTask; }
    }

    private sealed class UnusedStorage : IObjectStorage
    {
        public Task PutAsync(string key, Stream data, string contentType, long size, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> GetAsync(string key, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteAsync(string key, CancellationToken ct) => throw new NotSupportedException();
    }
}
