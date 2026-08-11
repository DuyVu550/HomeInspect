using System.Text.Json;
using Confluent.Kafka;
using HomeInspect.Application;
using HomeInspect.Contracts;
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
            catch (Exception e)
            {
                log.LogError(e, "Deletion cleanup batch failed");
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
        var batch = await db.DeletionCleanups.OrderBy(x => x.CreatedAtUtc).Take(20).ToListAsync(ct);

        foreach (var cleanup in batch)
        {
            try
            {
                var keys = JsonSerializer.Deserialize<string[]>(cleanup.ObjectKeysJson) ?? [];
                foreach (var key in keys)
                    await storage.DeleteAsync(key, ct);
                await cache.DeleteAsync(cleanup.InspectionId, ct);
                db.DeletionCleanups.Remove(cleanup);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                cleanup.Attempts++;
                cleanup.LastAttemptAtUtc = DateTime.UtcNow;
                cleanup.Error = e.ToString();
                log.LogWarning(e, "Deletion cleanup {CleanupId} failed; it will be retried", cleanup.Id);
            }
        }

        await db.SaveChangesAsync(ct);
        return batch.Count;
    }
}

public sealed class OutboxPublisher(
    IServiceScopeFactory scopes,
    IConfiguration config,
    ILogger<OutboxPublisher> log
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        IProducer<Null, string>? producer = null;
        try
        {
            producer = new ProducerBuilder<Null, string>(
                new ProducerConfig
                {
                    BootstrapServers = config["Kafka:BootstrapServers"] ?? "localhost:9092",
                    MessageTimeoutMs = 3000,
                }
            ).Build();
        }
        catch { }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var batch = await db
                    .Outbox.Where(x => x.ProcessedAtUtc == null)
                    .OrderBy(x => x.CreatedAtUtc)
                    .Take(20)
                    .ToListAsync(ct);

                foreach (var m in batch)
                {
                    bool published = false;
                    if (producer != null)
                    {
                        try
                        {
                            await producer.ProduceAsync(
                                m.Type,
                                new Message<Null, string> { Value = m.Payload },
                                ct
                            );
                            published = true;
                        }
                        catch { }
                    }

                    if (!published && m.Type == "inspection.analysis.requested")
                    {
                        var req = JsonSerializer.Deserialize<AnalysisRequested>(m.Payload);
                        if (req != null)
                        {
                            await ProcessAnalysisLocalAsync(scope.ServiceProvider, req.InspectionId, ct);
                        }
                    }

                    m.ProcessedAtUtc = DateTime.UtcNow;
                }

                if (batch.Count > 0)
                {
                    await db.SaveChangesAsync(ct);
                }
            }
            catch (Exception e)
            {
                log.LogError(e, "Outbox processing error");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    private static async Task ProcessAnalysisLocalAsync(IServiceProvider sp, Guid id, CancellationToken ct)
    {
        var db = sp.GetRequiredService<AppDbContext>();
        var storage = sp.GetRequiredService<IObjectStorage>();
        var analyzer = sp.GetRequiredService<IImageAnalyzer>();
        var cache = sp.GetRequiredService<IJobCache>();
        var logger = sp.GetRequiredService<ILogger<OutboxPublisher>>();

        var inspection = await db
            .InspectionSet.Include(x => x.Images)
            .Include(x => x.Findings)
            .SingleOrDefaultAsync(x => x.Id == id, ct);

        if (inspection is null)
            return;
        if (inspection.Status is not (InspectionStatus.Queued or InspectionStatus.Processing))
            return;

        inspection.Status = InspectionStatus.Processing;
        inspection.Error = null;
        await db.SaveChangesAsync(ct);
        await cache.SetAsync(id, "processing", ct);

        var streams = new List<(Stream Data, string ContentType)>();
        try
        {
            foreach (var image in inspection.Images)
                streams.Add((await storage.GetAsync(image.ObjectKey, ct), image.ContentType));

            var result = await analyzer.AnalyzeAsync(streams, ct);
            inspection.Findings.Clear();
            foreach (var finding in result.Findings)
            {
                inspection.Findings.Add(
                    new Finding
                    {
                        Category = finding.Category,
                        IssueFound = finding.IssueFound ?? finding.Title ?? "",
                        Title = finding.Title ?? finding.IssueFound ?? "",
                        Description = finding.Description,
                        Severity = Enum.TryParse<FindingSeverity>(finding.Severity, true, out var severity)
                            ? severity
                            : FindingSeverity.Info,
                        ActionRequired = finding.ActionRequired,
                        EstimatedCostRange = finding.EstimatedCostRange,
                        Confidence = Math.Clamp(finding.Confidence, 0, 1),
                    }
                );
            }
            inspection.Status = InspectionStatus.Completed;
            inspection.CompletedAtUtc = DateTime.UtcNow;
            await cache.SetAsync(id, "completed", ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            inspection.Status = InspectionStatus.Failed;
            inspection.Error = "Image analysis failed. Retry the inspection or contact support.";
            await cache.SetAsync(id, "failed", ct);
            logger.LogError(exception, "Local analysis failed for inspection {InspectionId}", id);
        }
        finally
        {
            foreach (var (stream, _) in streams)
                await stream.DisposeAsync();
            await db.SaveChangesAsync(ct);
        }
    }
}
