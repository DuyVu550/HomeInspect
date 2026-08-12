using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using HomeInspect.Application;
using HomeInspect.Contracts;
using HomeInspect.Domain;
using HomeInspect.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomeInspect.API.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/inspections")]
public sealed class InspectionsController(AppDbContext db, IObjectStorage storage, IJobCache cache)
    : ControllerBase
{
    private const int MaxImages = 25;
    private const long MaxBytes = 10_000_000;
    private Guid UserId =>
        Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!);

    private IQueryable<Inspection> Owned(Guid id) =>
        db.InspectionSet.Where(x => x.Id == id && x.Room!.Property!.OwnerId == UserId);

    [HttpPost]
    public async Task<ActionResult<InspectionResponse>> Create(
        CreateInspectionRequest request,
        CancellationToken ct
    )
    {
        if (
            !await db.RoomSet.AnyAsync(
                x => x.Id == request.RoomId && x.Property!.OwnerId == UserId,
                ct
            )
        )
            return NotFound();
        var inspection = new Inspection { RoomId = request.RoomId };
        db.Add(inspection);
        await db.SaveChangesAsync(ct);
        return Ok(Map(inspection));
    }

    [HttpPost("{id:guid}/images")]
    [RequestSizeLimit(50_000_000)]
    public async Task<IActionResult> Upload(
        Guid id,
        [FromForm] List<IFormFile> files,
        CancellationToken ct
    )
    {
        var inspection = await Owned(id).Include(x => x.Images).SingleOrDefaultAsync(ct);
        if (inspection is null)
            return NotFound();
        if (inspection.Status != InspectionStatus.Draft)
            return Conflict("Images can only be added to draft inspections.");
        if (files.Count == 0 || inspection.Images.Count + files.Count > MaxImages)
            return BadRequest($"An inspection supports 1-{MaxImages} images.");

        var hashes = inspection.Images.Select(x => x.Sha256).ToHashSet();
        var validated = new List<(IFormFile File, byte[] Bytes, string Hash)>();
        foreach (var file in files)
        {
            var result = await ValidateImage(file, ct);
            if (result.Error is not null)
                return BadRequest(result.Error);
            if (!hashes.Add(result.Hash!))
                return Conflict("Duplicate image content is not allowed.");
            validated.Add((file, result.Bytes!, result.Hash!));
        }

        var uploadedKeys = new List<string>();
        try
        {
            foreach (var item in validated)
            {
                var key = $"{UserId}/{id}/{Guid.NewGuid()}{ExtensionFor(item.File.ContentType)}";
                var size = item.Bytes.Length;
                using (var stream = new MemoryStream(item.Bytes, writable: false))
                {
                    await storage.PutAsync(key, stream, item.File.ContentType, size, ct);
                }
                uploadedKeys.Add(key);
                db.Add(
                    new InspectionImage
                    {
                        InspectionId = id,
                        ObjectKey = key,
                        ContentType = item.File.ContentType,
                        Sha256 = item.Hash,
                        Size = size,
                    }
                );
            }
            await db.SaveChangesAsync(ct);
            return NoContent();
        }
        catch
        {
            foreach (var key in uploadedKeys)
            {
                try
                {
                    await storage.DeleteAsync(key, CancellationToken.None);
                }
                catch { }
            }
            throw;
        }
    }

    [HttpPost("{id:guid}/analyze")]
    public async Task<IActionResult> Analyze(Guid id, CancellationToken ct)
    {
        var inspection = await Owned(id).Include(x => x.Images).SingleOrDefaultAsync(ct);
        if (inspection is null)
            return NotFound();
        if (inspection.Status is not (InspectionStatus.Draft or InspectionStatus.Failed))
            return Conflict("Only draft or failed inspections can be queued.");
        if (inspection.Images.Count == 0)
            return BadRequest("Upload at least one image first.");
        inspection.Status = InspectionStatus.Queued;
        inspection.Error = null;
        inspection.CompletedAtUtc = null;
        db.Outbox.Add(
            new OutboxMessage
            {
                Type = "inspection.analysis.requested",
                Payload = JsonSerializer.Serialize(new AnalysisRequested(id, DateTime.UtcNow)),
            }
        );
        await db.SaveChangesAsync(ct);
        await cache.SetAsync(id, "queued", ct);
        return Accepted(new { id, status = "queued" });
    }

    [HttpGet("{id:guid}/status")]
    public async Task<IActionResult> Status(Guid id, CancellationToken ct)
    {
        var inspection = await Owned(id).SingleOrDefaultAsync(ct);
        if (inspection is null)
            return NotFound();
        return Ok(
            new
            {
                id,
                status = await cache.GetAsync(id, ct)
                    ?? inspection.Status.ToString().ToLowerInvariant(),
                error = inspection.Error,
            }
        );
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<InspectionResponse>> Get(Guid id, CancellationToken ct)
    {
        var inspection = await Owned(id).Include(x => x.Findings).Include(x => x.Images).SingleOrDefaultAsync(ct);
        return inspection is null ? NotFound() : Map(inspection);
    }

    [HttpGet("{id:guid}/images/{imageId:guid}")]
    public async Task<IActionResult> GetImage(Guid id, Guid imageId, CancellationToken ct)
    {
        var inspection = await Owned(id).Include(x => x.Images).SingleOrDefaultAsync(ct);
        if (inspection is null) return NotFound();
        var img = inspection.Images.FirstOrDefault(x => x.Id == imageId);
        if (img is null) return NotFound();
        var stream = await storage.GetAsync(img.ObjectKey, ct);
        return File(stream, img.ContentType);
    }

    [HttpGet("{id:guid}/recommendations")]
    public async Task<ActionResult<IReadOnlyList<RecommendationGroup>>> Recommendations(
        Guid id,
        CancellationToken ct
    )
    {
        var inspection = await Owned(id).Include(x => x.Findings).Include(x => x.Images).SingleOrDefaultAsync(ct);
        return inspection is null ? NotFound() : Ok(FindingGrouper.Group(Map(inspection).Findings));
    }

    [HttpGet("room/{roomId:guid}/timeline")]
    public Task<List<TimelineItem>> Timeline(Guid roomId, CancellationToken ct) =>
        db
            .InspectionSet.Where(x => x.RoomId == roomId && x.Room!.Property!.OwnerId == UserId)
            .OrderByDescending(x => x.CreatedAtUtc)
            .Select(x => new TimelineItem(
                x.Id,
                x.CompletedAtUtc ?? x.CreatedAtUtc,
                x.Status.ToString(),
                x.Findings.Count
            ))
            .ToListAsync(ct);

    private static async Task<(byte[]? Bytes, string? Hash, string? Error)> ValidateImage(
        IFormFile file,
        CancellationToken ct
    )
    {
        if (file.ContentType is not ("image/jpeg" or "image/png" or "image/webp"))
            return (null, null, "Only JPEG, PNG, and WebP are supported.");
        if (file.Length <= 0 || file.Length > MaxBytes)
            return (null, null, "Each image must be non-empty and at most 10 MB.");
        await using var input = file.OpenReadStream();
        using var buffer = new MemoryStream((int)file.Length);
        await input.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        var valid = file.ContentType switch
        {
            "image/jpeg" => bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }),
            "image/png" => bytes
                .AsSpan()
                .StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
            "image/webp" => bytes.Length >= 12
                && bytes.AsSpan().StartsWith("RIFF"u8)
                && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8),
            _ => false,
        };
        return valid
            ? (bytes, Convert.ToHexString(SHA256.HashData(bytes)), null)
            : (null, null, "File content does not match its MIME type.");
    }

    private static string ExtensionFor(string type) =>
        type switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };

    private static InspectionResponse Map(Inspection i) =>
        new(
            i.Id,
            i.RoomId,
            i.Status.ToString(),
            i.CreatedAtUtc,
            i.CompletedAtUtc,
            i.Findings.Select(f => new FindingResponse(
                    f.Id,
                    f.Category,
                    f.IssueFound,
                    f.Title,
                    f.Description,
                    f.Severity.ToString(),
                    f.ActionRequired,
                    f.EstimatedCostRange,
                    f.Confidence
                ))
                .ToList(),
            i.Images.Select(img => new InspectionImageResponse(
                    img.Id,
                    img.ObjectKey,
                    img.ContentType,
                    img.Size,
                    $"/api/v1/inspections/{i.Id}/images/{img.Id}"
                ))
                .ToList()
        );
}
