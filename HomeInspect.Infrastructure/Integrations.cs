using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomeInspect.Application;
using HomeInspect.Contracts;
using HomeInspect.Domain;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Minio;
using Minio.DataModel.Args;

namespace HomeInspect.Infrastructure;

public sealed class TokenService(IConfiguration c) : ITokenService
{
    public string CreateAccessToken(AppUser u, out DateTime expires)
    {
        expires = DateTime.UtcNow.AddMinutes(c.GetValue("Jwt:AccessMinutes", 15));
        var key = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(
                c["Jwt:Secret"] ?? throw new InvalidOperationException("Jwt:Secret missing")
            )
        );
        var token = new JwtSecurityToken(
            c["Jwt:Issuer"],
            c["Jwt:Audience"],
            [
                new Claim(JwtRegisteredClaimNames.Sub, u.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Email, u.Email),
            ],
            expires: expires,
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256)
        );
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public string CreateRefreshToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));

    public string HashToken(string t) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(t)));
}

public sealed class RedisJobCache(IDistributedCache c) : IJobCache
{
    public Task SetAsync(Guid id, string s, CancellationToken ct) =>
        c.SetStringAsync(
            $"job:{id}",
            s,
            new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24),
            },
            ct
        );

    public Task<string?> GetAsync(Guid id, CancellationToken ct) =>
        c.GetStringAsync($"job:{id}", ct);
}

public sealed class MinioStorage(IMinioClient client, IConfiguration configuration) : IObjectStorage
{
    private readonly string bucket = configuration["Minio:Bucket"] ?? "inspections";
    private readonly SemaphoreSlim initializationLock = new(1, 1);
    private bool initialized;

    public async Task PutAsync(
        string key,
        Stream data,
        string contentType,
        long size,
        CancellationToken ct
    )
    {
        await EnsureBucketAsync(ct);
        await client.PutObjectAsync(
            new PutObjectArgs()
                .WithBucket(bucket)
                .WithObject(key)
                .WithStreamData(data)
                .WithObjectSize(size)
                .WithContentType(contentType),
            ct
        );
    }

    public async Task<Stream> GetAsync(string key, CancellationToken ct)
    {
        var result = new MemoryStream();
        await client.GetObjectAsync(
            new GetObjectArgs()
                .WithBucket(bucket)
                .WithObject(key)
                .WithCallbackStream(stream => stream.CopyTo(result)),
            ct
        );
        result.Position = 0;
        return result;
    }

    private async Task EnsureBucketAsync(CancellationToken ct)
    {
        if (initialized)
            return;
        await initializationLock.WaitAsync(ct);
        try
        {
            if (initialized)
                return;
            if (!await client.BucketExistsAsync(new BucketExistsArgs().WithBucket(bucket), ct))
                await client.MakeBucketAsync(new MakeBucketArgs().WithBucket(bucket), ct);
            initialized = true;
        }
        finally
        {
            initializationLock.Release();
        }
    }
}

public sealed class GeminiAnalyzer(HttpClient http, IConfiguration c) : IImageAnalyzer
{
    public async Task<AnalysisResult> AnalyzeAsync(
        IReadOnlyList<(Stream Data, string ContentType)> imgs,
        CancellationToken ct
    )
    {
        var parts = new List<object>
        {
            new
            {
                text = "Inspect these room images. Return JSON only: { findings:[{category,issue_found,title,description,severity,action_required,estimated_cost_range,confidence}], summary }. Category: e.g. Tường / Trần / Sàn / Điện nước / Cửa / Thiết bị. Severity: Low, Medium, High. issue_found: short description of issue in Vietnamese. action_required: action needed in Vietnamese. estimated_cost_range: cost estimate range e.g. 500k - 2tr VNĐ.",
            },
        };
        foreach (var (s, t) in imgs)
        {
            using var ms = new MemoryStream();
            await s.CopyToAsync(ms, ct);
            parts.Add(
                new
                {
                    inline_data = new
                    {
                        mime_type = t,
                        data = Convert.ToBase64String(ms.ToArray()),
                    },
                }
            );
        }
        var model = c["Gemini:Model"] ?? "gemini-1.5-flash";
        var key =
            c["Gemini:ApiKey"] ?? throw new InvalidOperationException("Gemini:ApiKey missing");
        using var r = await http.PostAsJsonAsync(
            $"v1beta/models/{model}:generateContent?key={Uri.EscapeDataString(key)}",
            new
            {
                contents = new[] { new { parts } },
                generationConfig = new { response_mime_type = "application/json" },
            },
            ct
        );
        r.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        if (
            !doc.RootElement.TryGetProperty("candidates", out var candidates)
            || candidates.GetArrayLength() == 0
        )
            throw new InvalidOperationException("Gemini returned no analysis candidate.");

        var text = candidates[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString();
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("Gemini returned an empty analysis response.");

        var result = JsonSerializer.Deserialize<AnalysisResult>(
            text,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
        );
        if (result?.Findings is null)
            throw new InvalidOperationException("Gemini returned an invalid analysis structure.");
        return result;
    }
}
