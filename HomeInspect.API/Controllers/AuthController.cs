using System.Security.Claims;
using HomeInspect.Application;
using HomeInspect.Contracts;
using HomeInspect.Domain;
using HomeInspect.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.RateLimiting;

namespace HomeInspect.API.Controllers;

[ApiController, Route("api/v1/auth")]
public sealed class AuthController(AppDbContext db, ITokenService tokens) : ControllerBase
{
    readonly PasswordHasher<AppUser> hasher = new();
    Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!);

    [HttpPost("register")]
    [EnableRateLimiting("auth")]
    public async Task<ActionResult<AuthResponse>> Register(RegisterRequest r, CancellationToken ct)
    {
        var email = r.Email.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(r.DisplayName) || r.Password.Length < 12)
            return BadRequest("Email, display name, and a password of at least 12 characters are required.");
        if (await db.Users.AnyAsync(x => x.Email == email, ct))
            return Conflict("Unable to create account with these details.");
        var u = new AppUser { Email = email, DisplayName = r.DisplayName.Trim() };
        u.PasswordHash = hasher.HashPassword(u, r.Password);
        db.Users.Add(u);
        return Ok(await Issue(u, ct));
    }

    [HttpPost("login")]
    [EnableRateLimiting("auth")]
    public async Task<ActionResult<AuthResponse>> Login(LoginRequest r, CancellationToken ct)
    {
        var u = await db.Users.SingleOrDefaultAsync(
            x => x.Email == r.Email.Trim().ToLowerInvariant(),
            ct
        );
        if (
            u is null
            || hasher.VerifyHashedPassword(u, u.PasswordHash, r.Password)
                == PasswordVerificationResult.Failed
        )
            return Unauthorized();
        return Ok(await Issue(u, ct));
    }

    [HttpPost("refresh")]
    [EnableRateLimiting("auth")]
    public async Task<ActionResult<AuthResponse>> Refresh(RefreshRequest r, CancellationToken ct)
    {
        var hash = tokens.HashToken(r.RefreshToken);
        var old = await db.RefreshTokenSet.SingleOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (old is null || old.ExpiresAtUtc <= DateTime.UtcNow)
            return Unauthorized();
        if (old.RevokedAtUtc is not null)
        {
            await RevokeFamily(old.FamilyId, ct);
            return Unauthorized();
        }

        var revoked = await db.RefreshTokenSet
            .Where(x => x.Id == old.Id && x.RevokedAtUtc == null && x.ExpiresAtUtc > DateTime.UtcNow)
            .ExecuteUpdateAsync(updates => updates.SetProperty(x => x.RevokedAtUtc, DateTime.UtcNow), ct);
        if (revoked == 0)
            return Unauthorized();

        var user = await db.Users.FindAsync([old.UserId], ct);
        return user is null ? Unauthorized() : Ok(await Issue(user, old.FamilyId, ct));
    }

    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout(RefreshRequest r, CancellationToken ct)
    {
        var hash = tokens.HashToken(r.RefreshToken);
        var token = await db.RefreshTokenSet.SingleOrDefaultAsync(
            x => x.TokenHash == hash && x.UserId == UserId,
            ct
        );
        if (token is null)
            return NoContent();
        await RevokeFamily(token.FamilyId, ct);
        return NoContent();
    }

    async Task RevokeFamily(Guid familyId, CancellationToken ct) =>
        await db.RefreshTokenSet
            .Where(x => x.FamilyId == familyId && x.RevokedAtUtc == null)
            .ExecuteUpdateAsync(updates => updates.SetProperty(x => x.RevokedAtUtc, DateTime.UtcNow), ct);

    Task<AuthResponse> Issue(AppUser user, CancellationToken ct) => Issue(user, Guid.NewGuid(), ct);

    async Task<AuthResponse> Issue(AppUser user, Guid familyId, CancellationToken ct)
    {
        var access = tokens.CreateAccessToken(user, out var exp);
        var raw = tokens.CreateRefreshToken();
        db.RefreshTokenSet.Add(new RefreshToken
        {
            UserId = user.Id,
            FamilyId = familyId,
            TokenHash = tokens.HashToken(raw),
            ExpiresAtUtc = DateTime.UtcNow.AddDays(30),
        });
        await db.SaveChangesAsync(ct);
        return new(access, raw, exp);
    }
}
