using HomeInspect.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Minio;

namespace HomeInspect.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection s, IConfiguration c)
    {
        var cs =
            c.GetConnectionString("MySql")
            ?? throw new InvalidOperationException("ConnectionStrings:MySql missing");
        s.AddDbContext<AppDbContext>(o => o.UseMySql(cs, ServerVersion.AutoDetect(cs)));
        s.AddScoped<IAppDbContext>(x => x.GetRequiredService<AppDbContext>());
        s.AddScoped<ITokenService, TokenService>();
        s.AddStackExchangeRedisCache(o =>
            o.Configuration = c.GetConnectionString("Redis") ?? "localhost:6379"
        );
        s.AddScoped<IJobCache, RedisJobCache>();
        s.AddSingleton<IMinioClient>(_ =>
            new MinioClient()
                .WithEndpoint(c["Minio:Endpoint"] ?? "localhost:9000")
                .WithCredentials(
                    c["Minio:AccessKey"] ?? "minioadmin",
                    c["Minio:SecretKey"] ?? "minioadmin"
                )
                .WithSSL(c.GetValue("Minio:UseSsl", false))
                .Build()
        );
        s.AddHttpClient<IObjectStorage, EternalAiStorage>();
        s.AddHttpClient<IImageAnalyzer, GeminiAnalyzer>(h =>
            h.BaseAddress = new Uri("https://generativelanguage.googleapis.com/")
        );
        return s;
    }
}
