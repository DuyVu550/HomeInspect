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
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> fallback = new();

    public async Task SetAsync(Guid id, string s, CancellationToken ct)
    {
        try
        {
            await c.SetStringAsync(
                $"job:{id}",
                s,
                new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(24),
                },
                ct
            );
        }
        catch
        {
            fallback[$"job:{id}"] = s;
        }
    }

    public async Task<string?> GetAsync(Guid id, CancellationToken ct)
    {
        try
        {
            var result = await c.GetStringAsync($"job:{id}", ct);
            if (result != null) return result;
        }
        catch { }
        fallback.TryGetValue($"job:{id}", out var val);
        return val;
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var key = $"job:{id}";
        try { await c.RemoveAsync(key, ct); } catch { }
        fallback.TryRemove(key, out _);
    }
}

public sealed class EternalAiStorage(HttpClient http, IConfiguration configuration) : IObjectStorage
{
    private readonly string localStoragePath = Path.GetFullPath("uploads");

    public async Task PutAsync(
        string key,
        Stream data,
        string contentType,
        long size,
        CancellationToken ct
    )
    {
        var filePath = GetLocalPath(key);
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        data.Position = 0;
        await using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await data.CopyToAsync(fs, ct);
        }
        data.Position = 0;

        try
        {
            using var content = new MultipartFormDataContent();
            using var streamContent = new StreamContent(data);
            streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
            content.Add(streamContent, "file", Path.GetFileName(key));

            using var response = await http.PostAsync("https://agent.api.eternalai.org/api/users/upload", content, ct);
        }
        catch { }
    }

    public async Task<Stream> GetAsync(string key, CancellationToken ct)
    {
        var filePath = GetLocalPath(key);
        if (File.Exists(filePath))
        {
            return new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        var altPath = Path.Combine(AppContext.BaseDirectory, "uploads", key.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(altPath))
        {
            return new FileStream(altPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        try
        {
            var response = await http.GetAsync($"https://agent.api.eternalai.org/api/users/upload/{key}", ct);
            if (response.IsSuccessStatusCode)
            {
                var ms = new MemoryStream();
                await response.Content.CopyToAsync(ms, ct);
                ms.Position = 0;
                return ms;
            }
        }
        catch { }

        throw new FileNotFoundException("Image object not found.", key);
    }

    private string GetLocalPath(string key) =>
        Path.Combine(localStoragePath, key.Replace('/', Path.DirectorySeparatorChar));

    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        var filePath = GetLocalPath(key);
        if (File.Exists(filePath))
            File.Delete(filePath);
    }
}

public sealed class GeminiAnalyzer(HttpClient http, IConfiguration c) : IImageAnalyzer
{
    public async Task<AnalysisResult> AnalyzeAsync(
        IReadOnlyList<(Stream Data, string ContentType)> imgs,
        CancellationToken ct
    )
    {
        var key = c["Gemini:ApiKey"];
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("Gemini API key is not configured.");

        var parts = new List<object>
        {
            new
            {
                text = """
                    Inspect the supplied room images and report only defects that are directly and clearly visible.
                    Do not infer hidden wiring, structural integrity, moisture, causes, code compliance, repair needs,
                    or costs without visible evidence. Do not turn normal objects or preventive checks into defects.
                    If an image is unclear, omit uncertain findings. If no supported defect is visible, return an empty
                    findings array. Respond with JSON only, without Markdown. Use Vietnamese text and exactly these keys:
                    findings[{category, issueFound, title, description, severity, actionRequired, estimatedCostRange,
                    confidence}] and summary. Severity must be Low, Medium, or High. Confidence must be between 0 and 1.
                    """,
            },
        };
        foreach (var (stream, contentType) in imgs)
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct);
            parts.Add(
                new
                {
                    inline_data = new
                    {
                        mime_type = contentType,
                        data = Convert.ToBase64String(ms.ToArray()),
                    },
                }
            );
        }

        var modelsToTry = new[]
        {
            c["Gemini:Model"] ?? "gemini-2.5-flash",
            "gemini-3.5-flash",
            "gemini-flash-latest",
        };
        Exception? lastError = null;
        http.DefaultRequestHeaders.Remove("x-goog-api-key");
        http.DefaultRequestHeaders.Add("x-goog-api-key", key);

        foreach (var model in modelsToTry.Distinct())
        {
            try
            {
                using var response = await http.PostAsJsonAsync(
                    $"v1beta/models/{model}:generateContent",
                    new
                    {
                        contents = new[] { new { parts } },
                        generationConfig = new
                        {
                            response_mime_type = "application/json",
                            response_schema = new
                            {
                                type = "OBJECT",
                                required = new[] { "findings", "summary" },
                                properties = new
                                {
                                    findings = new
                                    {
                                        type = "ARRAY",
                                        items = new
                                        {
                                            type = "OBJECT",
                                            required = new[]
                                            {
                                                "category", "issueFound", "title", "description", "severity",
                                                "actionRequired", "estimatedCostRange", "confidence",
                                            },
                                            properties = new
                                            {
                                                category = new { type = "STRING" },
                                                issueFound = new { type = "STRING" },
                                                title = new { type = "STRING" },
                                                description = new { type = "STRING" },
                                                severity = new { type = "STRING", @enum = new[] { "Low", "Medium", "High" } },
                                                actionRequired = new { type = "STRING" },
                                                estimatedCostRange = new { type = "STRING" },
                                                confidence = new { type = "NUMBER", minimum = 0, maximum = 1 },
                                            },
                                        },
                                    },
                                    summary = new { type = "STRING" },
                                },
                            },
                        },
                    },
                    ct
                );

                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException(
                        $"Gemini model {model} returned HTTP {(int)response.StatusCode}.",
                        null,
                        response.StatusCode
                    );

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (
                    !doc.RootElement.TryGetProperty("candidates", out var candidates)
                    || candidates.ValueKind != JsonValueKind.Array
                    || candidates.GetArrayLength() == 0
                )
                    throw new InvalidOperationException($"Gemini model {model} returned no candidates.");

                var text = candidates[0]
                    .GetProperty("content")
                    .GetProperty("parts")[0]
                    .GetProperty("text")
                    .GetString();
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidOperationException($"Gemini model {model} returned an empty result.");

                var result = JsonSerializer.Deserialize<AnalysisResult>(
                    text,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }
                );
                if (result?.Findings is null)
                    throw new InvalidOperationException($"Gemini model {model} returned an invalid result.");

                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                lastError = exception;
            }
        }

        throw new InvalidOperationException("Gemini analysis failed for all configured models.", lastError);
    }
}
