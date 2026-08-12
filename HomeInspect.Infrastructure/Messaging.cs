using System.Text.Json;
using Confluent.Kafka;
using HomeInspect.Application;
using HomeInspect.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HomeInspect.Infrastructure;

public sealed class DeletionCleanupProcessor(
    IServiceScopeFactory scopes,
    ILogger<DeletionCleanupProcessor> log
) : BackgroundService
{
    private const int BatchSize = 20;
    private const int MaxAttempts = 10;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ProcessBatchAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                log.LogError(exception, "Deletion cleanup batch failed");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
    }

    public async Task<int> ProcessBatchAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var cache = scope.ServiceProvider.GetRequiredService<IJobCache>();
        var now = DateTime.UtcNow;
        var ids = await db.DeletionCleanups
            .Where(x => x.DeadLetteredAtUtc == null
                && x.NextAttemptAtUtc <= now
                && (x.LeaseExpiresAtUtc == null || x.LeaseExpiresAtUtc <= now))
            .OrderBy(x => x.NextAttemptAtUtc)
            .Select(x => x.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
        var processed = 0;

        foreach (var id in ids)
        {
            var leaseId = Guid.NewGuid();
            var leaseExpiresAtUtc = DateTime.UtcNow.Add(LeaseDuration);
            var claimed = await db.DeletionCleanups
                .Where(x => x.Id == id
                    && x.DeadLetteredAtUtc == null
                    && x.NextAttemptAtUtc <= DateTime.UtcNow
                    && (x.LeaseExpiresAtUtc == null || x.LeaseExpiresAtUtc <= DateTime.UtcNow))
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(x => x.LeaseId, leaseId)
                    .SetProperty(x => x.LeaseExpiresAtUtc, leaseExpiresAtUtc), ct);
            if (claimed == 0)
                continue;

            var cleanup = await db.DeletionCleanups.SingleAsync(x => x.Id == id && x.LeaseId == leaseId, ct);
            processed++;
            try
            {
                var keys = JsonSerializer.Deserialize<string[]>(cleanup.ObjectKeysJson) ?? [];
                foreach (var key in keys)
                    await storage.DeleteAsync(key, ct);
                await cache.DeleteAsync(cleanup.InspectionId, ct);
                db.DeletionCleanups.Remove(cleanup);
                await db.SaveChangesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                await RecordFailureAsync(db, cleanup, exception, "Deletion cleanup", ct);
            }
        }

        return processed;
    }

    private async Task RecordFailureAsync(
        AppDbContext db,
        DeletionCleanup cleanup,
        Exception exception,
        string operation,
        CancellationToken ct
    )
    {
        cleanup.Attempts++;
        cleanup.LastAttemptAtUtc = DateTime.UtcNow;
        cleanup.LeaseId = null;
        cleanup.LeaseExpiresAtUtc = null;
        cleanup.Error = Truncate(exception.Message);
        if (cleanup.Attempts >= MaxAttempts)
        {
            cleanup.DeadLetteredAtUtc = DateTime.UtcNow;
            log.LogError(exception, "{Operation} {CleanupId} exhausted retry attempts", operation, cleanup.Id);
        }
        else
        {
            cleanup.NextAttemptAtUtc = DateTime.UtcNow.Add(RetryDelay(cleanup.Attempts));
            log.LogWarning(exception, "{Operation} {CleanupId} failed; retry {Attempt} is scheduled", operation, cleanup.Id, cleanup.Attempts);
        }
        await db.SaveChangesAsync(ct);
    }

    internal static TimeSpan RetryDelay(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(Math.Pow(2, Math.Max(attempts - 1, 0)), 300));

    internal static string Truncate(string value) => value[..Math.Min(value.Length, 1000)];
}

public sealed class OutboxPublisher(
    IServiceScopeFactory scopes,
    IConfiguration config,
    ILogger<OutboxPublisher> log
) : BackgroundService
{
    private const int BatchSize = 20;
    private const int MaxAttempts = 10;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var producer = new ProducerBuilder<string, string>(
            new ProducerConfig
            {
                BootstrapServers = config["Kafka:BootstrapServers"]
                    ?? throw new InvalidOperationException("Kafka:BootstrapServers missing"),
                MessageTimeoutMs = 5000,
                EnableIdempotence = true,
                Acks = Acks.All,
            }
        ).Build();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await ProcessBatchAsync(producer, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    log.LogError(exception, "Outbox processing error");
                }

                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            producer.Flush(TimeSpan.FromSeconds(5));
        }
    }

    private async Task ProcessBatchAsync(IProducer<string, string> producer, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var ids = await db.Outbox
            .Where(x => x.ProcessedAtUtc == null
                && x.DeadLetteredAtUtc == null
                && x.NextAttemptAtUtc <= now
                && (x.LeaseExpiresAtUtc == null || x.LeaseExpiresAtUtc <= now))
            .OrderBy(x => x.NextAttemptAtUtc)
            .Select(x => x.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var id in ids)
        {
            var leaseId = Guid.NewGuid();
            var leaseExpiresAtUtc = DateTime.UtcNow.Add(LeaseDuration);
            var claimed = await db.Outbox
                .Where(x => x.Id == id
                    && x.ProcessedAtUtc == null
                    && x.DeadLetteredAtUtc == null
                    && x.NextAttemptAtUtc <= DateTime.UtcNow
                    && (x.LeaseExpiresAtUtc == null || x.LeaseExpiresAtUtc <= DateTime.UtcNow))
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(x => x.LeaseId, leaseId)
                    .SetProperty(x => x.LeaseExpiresAtUtc, leaseExpiresAtUtc), ct);
            if (claimed == 0)
                continue;

            var message = await db.Outbox.SingleAsync(x => x.Id == id && x.LeaseId == leaseId, ct);
            try
            {
                await producer.ProduceAsync(
                    message.Type,
                    new Message<string, string> { Key = message.Id.ToString(), Value = message.Payload },
                    ct
                );
                message.ProcessedAtUtc = DateTime.UtcNow;
                message.LeaseId = null;
                message.LeaseExpiresAtUtc = null;
                message.Error = null;
                await db.SaveChangesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                message.Attempts++;
                message.LeaseId = null;
                message.LeaseExpiresAtUtc = null;
                message.Error = DeletionCleanupProcessor.Truncate(exception.Message);
                if (message.Attempts >= MaxAttempts)
                {
                    message.DeadLetteredAtUtc = DateTime.UtcNow;
                    log.LogError(exception, "Outbox message {MessageId} exhausted retry attempts", message.Id);
                }
                else
                {
                    message.NextAttemptAtUtc = DateTime.UtcNow.Add(DeletionCleanupProcessor.RetryDelay(message.Attempts));
                    log.LogWarning(exception, "Publishing outbox message {MessageId} failed; retry {Attempt} is scheduled", message.Id, message.Attempts);
                }
                await db.SaveChangesAsync(ct);
            }
        }
    }
}
