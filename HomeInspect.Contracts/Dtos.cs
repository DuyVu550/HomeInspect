using System.ComponentModel.DataAnnotations;

namespace HomeInspect.Contracts;

public sealed record RegisterRequest(
    [property: EmailAddress, Required, MaxLength(254)] string Email,
    [property: Required, MinLength(10), MaxLength(128)] string Password,
    [property: Required, MaxLength(100)] string DisplayName
);

public sealed record LoginRequest(
    [property: EmailAddress, Required, MaxLength(254)] string Email,
    [property: Required, MaxLength(128)] string Password
);

public sealed record RefreshRequest([property: Required] string RefreshToken);

public sealed record AuthResponse(string AccessToken, string RefreshToken, DateTime ExpiresAtUtc);

public sealed record CreatePropertyRequest(
    [property: Required, MaxLength(150)] string Name,
    [property: Required, MaxLength(500)] string Address
);

public sealed record PropertyResponse(Guid Id, string Name, string Address);

public sealed record CreateRoomRequest(
    [property: Required, MaxLength(150)] string Name,
    [property: MaxLength(2000)] string? Notes
);

public sealed record RoomResponse(Guid Id, Guid PropertyId, string Name, string? Notes);

public sealed record CreateInspectionRequest(Guid RoomId);

public sealed record InspectionResponse(
    Guid Id,
    Guid RoomId,
    string Status,
    DateTime CreatedAtUtc,
    DateTime? CompletedAtUtc,
    IReadOnlyList<FindingResponse> Findings
);

public sealed record FindingResponse(
    Guid Id,
    string Category,
    string IssueFound,
    string Title,
    string Description,
    string Severity,
    string ActionRequired,
    string EstimatedCostRange,
    double Confidence
);

public sealed record AnalysisRequested(Guid InspectionId, DateTime RequestedAtUtc);

public sealed record AnalysisFinding(
    string Category,
    string IssueFound,
    string Title,
    string Description,
    string Severity,
    string ActionRequired,
    string EstimatedCostRange,
    double Confidence
);

public sealed record AnalysisResult(IReadOnlyList<AnalysisFinding> Findings, string Summary);

public sealed record RecommendationGroup(
    string Category,
    string HighestSeverity,
    IReadOnlyList<FindingResponse> Findings
);

public sealed record TimelineItem(
    Guid InspectionId,
    DateTime DateUtc,
    string Status,
    int FindingCount
);
