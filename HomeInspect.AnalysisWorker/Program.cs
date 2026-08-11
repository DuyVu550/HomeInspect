using HomeInspect.AnalysisWorker;
using HomeInspect.Infrastructure;
using Microsoft.EntityFrameworkCore;

var b = Host.CreateApplicationBuilder(args);
b.Services.AddInfrastructure(b.Configuration);
b.Services.AddHostedService<Worker>();
var host = b.Build();
using (var scope = host.Services.CreateScope())
{
    await DatabaseSchema.InitializeAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>());
}
await host.RunAsync();
