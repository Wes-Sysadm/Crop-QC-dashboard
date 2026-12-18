using System.Security.Cryptography;
using System.Text.Json;
using System.Transactions;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Exceptions;

public sealed record AffectedRecord(string Kind, string RecordKey, int? WarehouseId);
public sealed record ExceptionObservation(string Domain, string Code, string Severity, int? WarehouseId,
    string ProvenCauseKey, string DetectionKey, string Cause, string Impact, string Recommendation,
    IReadOnlyList<AffectedRecord> Records, JsonElement Evidence, int? ActorId = null);

public interface IExceptionRecorder
{
    Task<Guid> RecordAsync(ExceptionObservation observation, CancellationToken ct);
}

/// <summary>One short, independent PostgreSQL transaction. Only trusted detectors supply
/// stable cause and detection keys. Never send mail or invoke business commands here.</summary>
public sealed class ExceptionRecorder(IDbContextFactory<CropQcDbContext> contexts) : IExceptionRecorder
{
    // Successful accounting revisions and their outbox event share the command commit.
    // No delivery, background activation or new transaction is started here.
    internal static void QueueAccountingRevision(CropQcDbContext db, int facility, long runId, long previousId,
        long revisionId, int actorId, DateTimeOffset recordedAt, string operationKey)
    {
        var root = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"ActualRun:AutomaticPackingRevision:{facility}:{runId}:{previousId}")));
        var parent = new OperationalException
        {
            RootHash = root,
            Domain = "Inventory",
            Code = "AutomaticPackingRevision",
            WarehouseId = facility,
            Severity = "Information",
            Status = "Resolved",
            Cause = "An earlier packing transaction required chronological accounting.",
            Impact = "The original production total is preserved. Accounting portions were revised.",
            Recommendation = "Review the linked revisions.",
            FirstSeen = recordedAt,
            LastSeen = recordedAt,
            Occurrences = 1
        };
        db.Add(parent);
        foreach (var (kind, id) in new[] { ("ActualRun", runId), ("ActualRunRevision", previousId), ("ActualRunRevision", revisionId) })
            db.Add(new ExceptionLink { ExceptionId = parent.Id, Kind = kind, RecordKey = id.ToString(), WarehouseId = facility });
        db.Add(new ExceptionEvent
        {
            ExceptionId = parent.Id,
            Kind = "AccountingRevisionQueued",
            EventKey = root,
            ActorId = actorId,
            RecordedAt = recordedAt,
            EvidenceJson = JsonSerializer.Serialize(new
            { runId, previousId, revisionId, operationKey, recipient = "Owner" })
        });
    }

    public async Task<Guid> RecordAsync(ExceptionObservation observation, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(observation.ProvenCauseKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(observation.DetectionKey);
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            observation.Domain,
            observation.Code,
            observation.WarehouseId,
            observation.ProvenCauseKey
        }));
        var root = Convert.ToHexString(hash);
        var detection = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(observation.DetectionKey)));
        using var suppressed = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        // Hash collisions here only serialize unrelated writes. The unique key uses the full hash.
        var mutex = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(hash);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({mutex})", ct);
        var now = DateTimeOffset.UtcNow;
        var parent = await db.Set<OperationalException>().SingleOrDefaultAsync(x => x.RootHash == root, ct);
        if (parent == null)
        {
            parent = new()
            {
                RootHash = root,
                Domain = observation.Domain,
                Code = observation.Code,
                WarehouseId = observation.WarehouseId,
                Severity = observation.Severity,
                Cause = observation.Cause,
                Impact = observation.Impact,
                Recommendation = observation.Recommendation,
                FirstSeen = now,
                LastSeen = now
            };
            db.Add(parent);
            // Durable intent, no dispatcher in this release.
            Append("DiscoveryQueued", "initial", "{}");
        }
        var links = await db.Set<ExceptionLink>().Where(x => x.ExceptionId == parent.Id).ToListAsync(ct);
        var known = links.ToDictionary(x => (x.Kind, x.RecordKey), x => x.WarehouseId);
        foreach (var record in observation.Records)
        {
            var key = (record.Kind, record.RecordKey);
            if (known.TryAdd(key, record.WarehouseId))
                db.Add(new ExceptionLink { ExceptionId = parent.Id, Kind = record.Kind, RecordKey = record.RecordKey, WarehouseId = record.WarehouseId });
            else if (known[key] != record.WarehouseId)
                throw new InvalidOperationException("Conflicting facility for exception reference.");
        }
        if (!await db.Set<ExceptionEvent>().AnyAsync(x => x.ExceptionId == parent.Id && x.Kind == "Detected" && x.EventKey == detection, ct))
        {
            parent.Occurrences++;
            if (now > parent.LastSeen) parent.LastSeen = now;
            Append("Detected", detection, JsonSerializer.Serialize(new { observation.Evidence, observation.Records }));
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return parent.Id;

        void Append(string kind, string key, string evidence) => db.Add(new ExceptionEvent
        {
            ExceptionId = parent.Id,
            Kind = kind,
            EventKey = key,
            ActorId = observation.ActorId,
            RecordedAt = now,
            EvidenceJson = evidence
        });
    }
}
