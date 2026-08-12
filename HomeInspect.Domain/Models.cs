namespace HomeInspect.Domain;

public abstract class Entity
{
    public Guid Id { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AppUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public List<Property> Properties { get; set; } = [];
}

public sealed class Property : Entity
{
    public Guid OwnerId { get; set; }
    public AppUser? Owner { get; set; }
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public List<Room> Rooms { get; set; } = [];
}

public sealed class Room : Entity
{
    public Guid PropertyId { get; set; }
    public Property? Property { get; set; }
    public string Name { get; set; } = "";
    public string? Notes { get; set; }
    public List<Inspection> Inspections { get; set; } = [];
}

public enum InspectionStatus
{
    Draft,
    Queued,
    Processing,
    Completed,
    Failed,
}

public enum FindingSeverity
{
    Info,
    Low,
    Medium,
    High,
    Critical,
}

public sealed class Inspection : Entity
{
    public Guid RoomId { get; set; }
    public Room? Room { get; set; }
    public InspectionStatus Status { get; set; }
    public DateTime? ProcessingStartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public string? Error { get; set; }
    public List<InspectionImage> Images { get; set; } = [];
    public List<Finding> Findings { get; set; } = [];
}

public sealed class InspectionImage : Entity
{
    public Guid InspectionId { get; set; }
    public Inspection? Inspection { get; set; }
    public string ObjectKey { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
}

public sealed class Finding : Entity
{
    public Guid InspectionId { get; set; }
    public Inspection? Inspection { get; set; }
    public string Category { get; set; } = "";
    public string IssueFound { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public FindingSeverity Severity { get; set; }
    public string ActionRequired { get; set; } = "";
    public string EstimatedCostRange { get; set; } = "";
    public double Confidence { get; set; }
}

public sealed class RefreshToken : Entity
{
    public Guid UserId { get; set; }
    public Guid FamilyId { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public bool IsActive => RevokedAtUtc is null && ExpiresAtUtc > DateTime.UtcNow;
}

public sealed class OutboxMessage : Entity
{
    public string Type { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTime? ProcessedAtUtc { get; set; }
    public DateTime NextAttemptAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public Guid? LeaseId { get; set; }
    public int Attempts { get; set; }
    public DateTime? DeadLetteredAtUtc { get; set; }
    public string? Error { get; set; }
}

public sealed class DeletionCleanup : Entity
{
    public Guid InspectionId { get; set; }
    public string ObjectKeysJson { get; set; } = "[]";
    public DateTime NextAttemptAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LeaseExpiresAtUtc { get; set; }
    public Guid? LeaseId { get; set; }
    public int Attempts { get; set; }
    public DateTime? LastAttemptAtUtc { get; set; }
    public DateTime? DeadLetteredAtUtc { get; set; }
    public string? Error { get; set; }
}
