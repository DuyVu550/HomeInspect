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
        var minioEndpoint = c["Minio:Endpoint"]
            ?? throw new InvalidOperationException("Minio:Endpoint missing");
        var minioAccessKey = c["Minio:AccessKey"]
            ?? throw new InvalidOperationException("Minio:AccessKey missing");
        var minioSecretKey = c["Minio:SecretKey"]
            ?? throw new InvalidOperationException("Minio:SecretKey missing");
        _ = c["Minio:Bucket"] ?? throw new InvalidOperationException("Minio:Bucket missing");
        s.AddSingleton<IMinioClient>(_ =>
            new MinioClient()
                .WithEndpoint(minioEndpoint)
                .WithCredentials(minioAccessKey, minioSecretKey)
                .WithSSL(c.GetValue("Minio:UseSsl", false))
                .Build()
        );
        s.AddScoped<IObjectStorage, MinioObjectStorage>();
        s.AddHttpClient<IImageAnalyzer, GeminiAnalyzer>(h =>
        {
            h.BaseAddress = new Uri("https://generativelanguage.googleapis.com/");
            h.Timeout = TimeSpan.FromSeconds(c.GetValue("Gemini:TimeoutSeconds", 60));
        });
        return s;
    }
}
