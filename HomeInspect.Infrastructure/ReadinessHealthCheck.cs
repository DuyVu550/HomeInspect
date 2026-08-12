using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Minio;
using Minio.DataModel.Args;

namespace HomeInspect.Infrastructure;

public sealed class ReadinessHealthCheck(
    AppDbContext db,
    IDistributedCache cache,
    IMinioClient minio,
    IConfiguration configuration
) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken ct = default
    )
    {
        try
        {
            if (!await db.Database.CanConnectAsync(ct))
                return HealthCheckResult.Unhealthy("MySQL is unavailable.");

            await cache.GetAsync("health:ready", ct);

            var bucket = configuration["Minio:Bucket"]
                ?? throw new InvalidOperationException("Minio:Bucket missing");
            if (!await minio.BucketExistsAsync(new BucketExistsArgs().WithBucket(bucket), ct))
                return HealthCheckResult.Unhealthy("MinIO bucket is unavailable.");

            var bootstrapServers = configuration["Kafka:BootstrapServers"]
                ?? throw new InvalidOperationException("Kafka:BootstrapServers missing");
            using var admin = new AdminClientBuilder(new AdminClientConfig
            {
                BootstrapServers = bootstrapServers,
                SocketTimeoutMs = 3000,
            }).Build();
            await Task.Run(() => admin.GetMetadata(TimeSpan.FromSeconds(3)), ct);
            return HealthCheckResult.Healthy();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return HealthCheckResult.Unhealthy("A required dependency is unavailable.", exception);
        }
    }
}
