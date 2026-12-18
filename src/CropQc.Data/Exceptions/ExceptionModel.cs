using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Exceptions;

public sealed class OperationalException
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string RootHash { get; set; }
    public required string Domain { get; set; }
    public required string Code { get; set; }
    public required string Severity { get; set; }
    public int? WarehouseId { get; set; }
    public required string Cause { get; set; }
    public required string Impact { get; set; }
    public required string Recommendation { get; set; }
    public DateTimeOffset FirstSeen { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public long Occurrences { get; set; }
    public string Status { get; set; } = "Open";
    public int? AssignedUserId { get; set; }
}

// Each reference carries its own access boundary. No cascading foreign keys to business records.
public sealed class ExceptionLink
{
    public Guid ExceptionId { get; set; }
    public required string Kind { get; set; }
    public required string RecordKey { get; set; }
    public int? WarehouseId { get; set; }
}

public sealed class ExceptionEvent
{
    public long Id { get; set; }
    public Guid ExceptionId { get; set; }
    public required string Kind { get; set; }
    public required string EventKey { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public int? ActorId { get; set; }
    public required string EvidenceJson { get; set; }
}

internal static class ExceptionModel
{
    internal static void Configure(ModelBuilder model)
    {
        var parent = model.Entity<OperationalException>();
        parent.ToTable("OperationalExceptions");
        parent.HasIndex(x => x.RootHash).IsUnique();
        parent.HasIndex(x => new { x.Status, x.WarehouseId, x.LastSeen });
        parent.Property(x => x.Occurrences).IsConcurrencyToken();
        var link = model.Entity<ExceptionLink>();
        link.ToTable("ExceptionLinks");
        link.HasKey(x => new { x.ExceptionId, x.Kind, x.RecordKey });
        link.HasIndex(x => new { x.Kind, x.RecordKey });
        link.HasOne<OperationalException>().WithMany().HasForeignKey(x => x.ExceptionId).OnDelete(DeleteBehavior.Restrict);
        var history = model.Entity<ExceptionEvent>();
        history.ToTable("ExceptionEvents");
        history.HasIndex(x => new { x.ExceptionId, x.Kind, x.EventKey }).IsUnique();
        history.HasOne<OperationalException>().WithMany().HasForeignKey(x => x.ExceptionId).OnDelete(DeleteBehavior.Restrict);
    }
}
