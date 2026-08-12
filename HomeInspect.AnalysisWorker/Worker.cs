using System.Text.Json;
using Confluent.Kafka;
using HomeInspect.Application;
using HomeInspect.Contracts;
using HomeInspect.Domain;
using HomeInspect.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace HomeInspect.AnalysisWorker;

public sealed class Worker(
    IServiceScopeFactory scopes,
    IConfiguration config,
    ILogger<Worker> logger
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var consumer = new ConsumerBuilder<Ignore, string>(
            new ConsumerConfig
            {
                BootstrapServers = config["Kafka:BootstrapServers"] ?? "localhost:9092",
                GroupId = config["Kafka:GroupId"] ?? "homeinspect-analysis",
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoCommit = false,
            }
        ).Build();
        consumer.Subscribe("inspection.analysis.requested");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var message = consumer.Consume(ct);
                var request =
                    JsonSerializer.Deserialize<AnalysisRequested>(message.Message.Value)
                    ?? throw new JsonException("Invalid request.");
                await Process(request.InspectionId, ct);
                consumer.Commit(message);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogError(exception, "Analysis message processing failed");
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    private async Task Process(Guid id, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var analyzer = scope.ServiceProvider.GetRequiredService<IImageAnalyzer>();
        var cache = scope.ServiceProvider.GetRequiredService<IJobCache>();
        var claimed = await db
            .InspectionSet.Where(x => x.Id == id && x.Status == InspectionStatus.Queued)
            .ExecuteUpdateAsync(
                updates => updates
                    .SetProperty(x => x.Status, InspectionStatus.Processing)
                    .SetProperty(x => x.ProcessingStartedAtUtc, DateTime.UtcNow)
                    .SetProperty(x => x.Error, (string?)null),
                ct
            );
        if (claimed == 0)
            return;

        var inspection = await db
            .InspectionSet.Include(x => x.Images)
            .Include(x => x.Findings)
            .SingleAsync(x => x.Id == id, ct);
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
                        Severity = Enum.TryParse<FindingSeverity>(
                            finding.Severity,
                            true,
                            out var severity
                        )
                            ? severity
                            : FindingSeverity.Info,
                        ActionRequired = finding.ActionRequired,
                        EstimatedCostRange = finding.EstimatedCostRange,
                        Confidence = Math.Clamp(finding.Confidence, 0, 1),
                    }
                );
            }
            inspection.Status = InspectionStatus.Completed;
            inspection.ProcessingStartedAtUtc = null;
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
            inspection.ProcessingStartedAtUtc = null;
            inspection.Error = "Image analysis failed. Retry the inspection or contact support.";
            await cache.SetAsync(id, "failed", ct);
            logger.LogError(exception, "Analysis failed for inspection {InspectionId}", id);
        }
        finally
        {
            foreach (var (stream, _) in streams)
                await stream.DisposeAsync();
            await db.SaveChangesAsync(ct);
        }
    }
}
