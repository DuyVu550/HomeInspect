using System.Security.Claims;
using HomeInspect.Contracts;
using HomeInspect.Domain;
using HomeInspect.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomeInspect.API.Controllers;

[ApiController, Authorize, Route("api/v1/properties")]
public sealed class PropertiesController(AppDbContext db) : ControllerBase
{
    Guid UserId =>
        Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!);

    [HttpGet]
    public async Task<IReadOnlyList<PropertyResponse>> List(CancellationToken ct) =>
        await db
            .PropertySet.Where(x => x.OwnerId == UserId)
            .Select(x => new PropertyResponse(x.Id, x.Name, x.Address))
            .ToListAsync(ct);

    [HttpPost]
    public async Task<ActionResult<PropertyResponse>> Create(
        CreatePropertyRequest r,
        CancellationToken ct
    )
    {
        var p = new Property
        {
            OwnerId = UserId,
            Name = r.Name.Trim(),
            Address = r.Address.Trim(),
        };
        db.Add(p);
        await db.SaveChangesAsync(ct);
        return CreatedAtAction(
            nameof(Get),
            new { id = p.Id },
            new PropertyResponse(p.Id, p.Name, p.Address)
        );
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<PropertyResponse>> Get(Guid id, CancellationToken ct)
    {
        var p = await db.PropertySet.SingleOrDefaultAsync(
            x => x.Id == id && x.OwnerId == UserId,
            ct
        );
        return p is null ? NotFound() : new PropertyResponse(p.Id, p.Name, p.Address);
    }

    [HttpPost("{id:guid}/rooms")]
    public async Task<ActionResult<RoomResponse>> AddRoom(
        Guid id,
        CreateRoomRequest r,
        CancellationToken ct
    )
    {
        if (!await db.PropertySet.AnyAsync(x => x.Id == id && x.OwnerId == UserId, ct))
            return NotFound();
        var room = new Room
        {
            PropertyId = id,
            Name = r.Name.Trim(),
            Notes = r.Notes,
        };
        db.Add(room);
        await db.SaveChangesAsync(ct);
        return Ok(new RoomResponse(room.Id, id, room.Name, room.Notes));
    }

    [HttpGet("{id:guid}/rooms")]
    public async Task<IReadOnlyList<RoomResponse>> Rooms(Guid id, CancellationToken ct) =>
        await db
            .RoomSet.Where(x => x.PropertyId == id && x.Property!.OwnerId == UserId)
            .Select(x => new RoomResponse(x.Id, x.PropertyId, x.Name, x.Notes))
            .ToListAsync(ct);
}
