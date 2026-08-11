using HomeInspect.Application;
using HomeInspect.Contracts;
using HomeInspect.Domain;
using HomeInspect.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomeInspect.API.Controllers;

[ApiController, Route("api/v1/auth")]
public sealed class AuthController(AppDbContext db, ITokenService tokens) : ControllerBase
{
    readonly PasswordHasher<AppUser> hasher = new();

    [HttpPost("register")]
    public async Task<ActionResult<AuthResponse>> Register(RegisterRequest r, CancellationToken ct)
    {
        var email = r.Email.Trim().ToLowerInvariant();
        if (await db.Users.AnyAsync(x => x.Email == email, ct))
            return Conflict("Email already registered");
        var u = new AppUser { Email = email, DisplayName = r.DisplayName.Trim() };
        u.PasswordHash = hasher.HashPassword(u, r.Password);
        db.Users.Add(u);
        return Ok(await Issue(u, ct));
    }

    [HttpPost("login")]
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
    public async Task<ActionResult<AuthResponse>> Refresh(RefreshRequest r, CancellationToken ct)
    {
        var hash = tokens.HashToken(r.RefreshToken);
        var old = await db.RefreshTokenSet.SingleOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (old is null || !old.IsActive)
            return Unauthorized();
        old.RevokedAtUtc = DateTime.UtcNow;
        var u = await db.Users.FindAsync([old.UserId], ct);
        return u is null ? Unauthorized() : Ok(await Issue(u, ct));
    }

    async Task<AuthResponse> Issue(AppUser u, CancellationToken ct)
    {
        var access = tokens.CreateAccessToken(u, out var exp);
        var raw = tokens.CreateRefreshToken();
        db.RefreshTokenSet.Add(
            new RefreshToken
            {
                UserId = u.Id,
                TokenHash = tokens.HashToken(raw),
                ExpiresAtUtc = DateTime.UtcNow.AddDays(30),
            }
        );
        await db.SaveChangesAsync(ct);
        return new(access, raw, exp);
    }
}
