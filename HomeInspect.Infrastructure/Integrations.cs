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
using Microsoft.Extensions.Logging;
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

public sealed class RedisJobCache(IDistributedCache c, ILogger<RedisJobCache> log) : IJobCache
{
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
        catch (Exception exception)
        {
            log.LogWarning(exception, "Redis unavailable while caching inspection {InspectionId} status", id);
        }
    }

    public async Task<string?> GetAsync(Guid id, CancellationToken ct)
    {
        try
        {
            return await c.GetStringAsync($"job:{id}", ct);
        }
        catch (Exception exception)
        {
            log.LogWarning(exception, "Redis unavailable while reading inspection {InspectionId} status", id);
            return null;
        }
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        try
        {
            await c.RemoveAsync($"job:{id}", ct);
        }
        catch (Exception exception)
        {
            log.LogWarning(exception, "Redis unavailable while deleting inspection {InspectionId} status", id);
        }
    }
}

public sealed class MinioObjectStorage(IMinioClient minio, IConfiguration configuration) : IObjectStorage
{
    private readonly string bucket =
        configuration["Minio:Bucket"]
        ?? throw new InvalidOperationException("Minio:Bucket missing");

    public async Task PutAsync(
        string key,
        Stream data,
        string contentType,
        long size,
        CancellationToken ct
    )
    {
        if (!await minio.BucketExistsAsync(new BucketExistsArgs().WithBucket(bucket), ct))
            await minio.MakeBucketAsync(new MakeBucketArgs().WithBucket(bucket), ct);

        await minio.PutObjectAsync(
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
        try
        {
            await minio.GetObjectAsync(
                new GetObjectArgs()
                    .WithBucket(bucket)
                    .WithObject(key)
                    .WithCallbackStream(stream => stream.CopyTo(result)),
                ct
            );
            result.Position = 0;
            return result;
        }
        catch
        {
            await result.DisposeAsync();
            throw;
        }
    }

    public async Task DeleteAsync(string key, CancellationToken ct) =>
        await minio.RemoveObjectAsync(
            new RemoveObjectArgs().WithBucket(bucket).WithObject(key),
            ct
        );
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

        var model = c["Gemini:Model"] ?? "gemini-2.5-flash";
        var maxAttempts = Math.Clamp(c.GetValue("Gemini:MaxAttempts", 3), 1, 5);
        Exception? lastError = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"v1beta/models/{model}:generateContent"
                );
                request.Headers.Add("x-goog-api-key", key);
                request.Content = JsonContent.Create(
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
                    }
                );
                using var response = await http.SendAsync(request, ct);

                if (!response.IsSuccessStatusCode)
                {
                    var exception = new HttpRequestException(
                        $"Gemini model {model} returned HTTP {(int)response.StatusCode}.",
                        null,
                        response.StatusCode
                    );
                    if (IsTransient(response.StatusCode) && attempt < maxAttempts)
                    {
                        lastError = exception;
                        await Task.Delay(GetRetryDelay(attempt, response.Headers.RetryAfter), ct);
                        continue;
                    }
                    throw exception;
                }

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
            catch (HttpRequestException exception) when (IsTransient(exception.StatusCode))
            {
                lastError = exception;
                if (attempt < maxAttempts)
                    await Task.Delay(GetRetryDelay(attempt, null), ct);
            }
            catch (HttpRequestException exception)
            {
                throw new InvalidOperationException(
                    $"Gemini analysis failed for all configured models. Verify the API key, model, quota, and request payload.",
                    exception
                );
            }
            catch (TaskCanceledException exception) when (!ct.IsCancellationRequested && attempt < maxAttempts)
            {
                lastError = exception;
                await Task.Delay(GetRetryDelay(attempt, null), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Gemini returned an invalid analysis response.", exception);
            }
        }

        throw new TimeoutException(
            $"Gemini did not complete after {maxAttempts} attempts. The inspection can be queued again.",
            lastError
        );
    }

    private static bool IsTransient(System.Net.HttpStatusCode? statusCode) =>
        statusCode is System.Net.HttpStatusCode.RequestTimeout
            or System.Net.HttpStatusCode.TooManyRequests
            or System.Net.HttpStatusCode.InternalServerError
            or System.Net.HttpStatusCode.BadGateway
            or System.Net.HttpStatusCode.ServiceUnavailable
            or System.Net.HttpStatusCode.GatewayTimeout;

    private static TimeSpan GetRetryDelay(int attempt, System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter)
    {
        var fallback = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt - 1), 4));
        var requested = retryAfter?.Delta
            ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        return requested is { } delay && delay > TimeSpan.Zero
            ? delay > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delay
            : fallback;
    }
}
