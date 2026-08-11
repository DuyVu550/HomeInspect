using Confluent.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HomeInspect.Infrastructure;

public sealed class OutboxPublisher(
    IServiceScopeFactory scopes,
    IConfiguration config,
    ILogger<OutboxPublisher> log
) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var producer = new ProducerBuilder<Null, string>(
            new ProducerConfig
            {
                BootstrapServers = config["Kafka:BootstrapServers"] ?? "localhost:9092",
            }
        ).Build();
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
                    await producer.ProduceAsync(
                        m.Type,
                        new Message<Null, string> { Value = m.Payload },
                        ct
                    );
                    m.ProcessedAtUtc = DateTime.UtcNow;
                }
                await db.SaveChangesAsync(ct);
            }
            catch (Exception e)
            {
                log.LogError(e, "Outbox publish failed");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }
}
