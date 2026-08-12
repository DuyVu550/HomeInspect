using HomeInspect.Domain;
using HomeInspect.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace HomeInspect.AnalysisWorker;

public sealed class ProcessingRecoveryService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    ILogger<ProcessingRecoveryService> log
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var timeoutMinutes = Math.Clamp(configuration.GetValue("Analysis:ProcessingTimeoutMinutes", 15), 5, 120);
        var timeout = TimeSpan.FromMinutes(timeoutMinutes);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var expiredBefore = DateTime.UtcNow.Subtract(timeout);
                var recovered = await db.InspectionSet
                    .Where(x => x.Status == InspectionStatus.Processing
                        && x.ProcessingStartedAtUtc != null
                        && x.ProcessingStartedAtUtc <= expiredBefore)
                    .ExecuteUpdateAsync(updates => updates
                        .SetProperty(x => x.Status, InspectionStatus.Failed)
                        .SetProperty(x => x.ProcessingStartedAtUtc, (DateTime?)null)
                        .SetProperty(x => x.Error, "Image analysis timed out. Retry the inspection."), ct);
                if (recovered > 0)
                    log.LogWarning("Marked {InspectionCount} expired processing inspections as failed", recovered);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                log.LogError(exception, "Inspection processing recovery failed");
            }

            await Task.Delay(TimeSpan.FromMinutes(1), ct);
        }
    }
}
