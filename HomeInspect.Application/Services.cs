using HomeInspect.Contracts;
using HomeInspect.Domain;

namespace HomeInspect.Application;

public interface IAppDbContext
{
    IQueryable<Property> Properties { get; }
    IQueryable<Room> Rooms { get; }
    IQueryable<Inspection> Inspections { get; }
    IQueryable<RefreshToken> RefreshTokens { get; }
    void Add<T>(T entity)
        where T : class;
    Task<int> SaveChangesAsync(CancellationToken ct = default);
}

public interface ITokenService
{
    string CreateAccessToken(AppUser user, out DateTime expires);
    string CreateRefreshToken();
    string HashToken(string token);
}

public interface IObjectStorage
{
    Task PutAsync(string key, Stream data, string contentType, long size, CancellationToken ct);
    Task<Stream> GetAsync(string key, CancellationToken ct);
    Task DeleteAsync(string key, CancellationToken ct);
}

public interface IJobCache
{
    Task SetAsync(Guid id, string status, CancellationToken ct);
    Task<string?> GetAsync(Guid id, CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);
}

public interface IImageAnalyzer
{
    Task<AnalysisResult> AnalyzeAsync(
        IReadOnlyList<(Stream Data, string ContentType)> images,
        CancellationToken ct
    );
}

public static class FindingGrouper
{
    public static IReadOnlyList<RecommendationGroup> Group(IEnumerable<FindingResponse> findings) =>
        findings
            .GroupBy(x => x.Category, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RecommendationGroup(
                g.Key,
                g.OrderByDescending(x => SeverityRank(x.Severity)).First().Severity,
                g.OrderByDescending(x => SeverityRank(x.Severity)).ToList()
            ))
            .OrderByDescending(x => SeverityRank(x.HighestSeverity))
            .ToList();

    private static int SeverityRank(string value) =>
        value.ToLowerInvariant() switch
        {
            "critical" => 5,
            "high" => 4,
            "medium" => 3,
            "low" => 2,
            _ => 1,
        };
}
