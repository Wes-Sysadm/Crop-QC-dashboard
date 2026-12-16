using System.Data;
using CropQc.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Web.Services;

public sealed partial class DashboardDataService
{
    public async Task<RoomDashboardExportSnapshot?> GetRoomDashboardExportAsync(
        RoomExportScope scope, RoomSummaryFilterForm? filter, int? roomId, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(scope)) throw new ArgumentOutOfRangeException(nameof(scope));
        if (scope == RoomExportScope.Room && roomId is not > 0) return null;
        // PostgreSQL MVCC: one fresh snapshot without row locks or a transaction held during XLSX creation.
        await using var transaction = await dbContext.Database.BeginTransactionAsync(
            dbContext.Database.IsNpgsql() ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable, cancellationToken);
        if (dbContext.Database.IsNpgsql())
            await dbContext.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
        var asOf = BusinessTime.UtcNow;
        var applied = NormalizeRoomSummaryFilter(scope == RoomExportScope.Filtered
            ? filter : new RoomSummaryFilterForm { Facility = "All", EbsLocation = "All EBS", RoomStatus = "All" });
        if (scope == RoomExportScope.Room && !await dbContext.Rooms.AsNoTracking()
                .AnyAsync(x => x.Id == roomId && x.IsActive, cancellationToken)) return null;

        var snapshots = (await BuildDashboardCurrentInventorySnapshotsAsync(
                scope == RoomExportScope.Room ? roomId : null, cancellationToken))
            .Where(x => FacilityContext.Matches(x.Facility, x.Facility, applied.Facility)).ToList();
        var profiles = await LoadRoomQualityProfilesAsync(snapshots.Select(x => x.QcIdentity)
            .Where(x => x is not null).Select(x => x!).DistinctBy(x => x.LookupKey).ToList(), cancellationToken);
        var lotQc = new Dictionary<string, RoomQcSummary>(StringComparer.OrdinalIgnoreCase);
        var rooms = (await BuildDashboardRoomSummariesAsync(snapshots, applied, cancellationToken, profiles, lotQc))
            .Where(x => scope != RoomExportScope.Room || x.RoomId == roomId)
            .Where(x => string.IsNullOrEmpty(applied.Variety) || x.VarietyColorSegments.Any(v =>
                v.VarietyKey.Equals(applied.Variety, StringComparison.OrdinalIgnoreCase))).ToList();
        var ids = rooms.Select(x => x.RoomId).ToArray();
        var lots = (await BuildRoomLotSummariesAsync(null, cancellationToken, ids, readOnlyExport: true))
            .Where(x => x.CurrentBins > 0).OrderBy(x => x.RoomId).ThenBy(x => x.CanonicalVarietyName)
            .ThenBy(x => x.ProductionType).ThenBy(x => x.IsOrganic).ThenBy(x => x.GrowerNumber)
            .ThenBy(x => x.GrowerLotId).ThenBy(x => x.InventoryKey).ToList();
        // Canonical readers have already reconciled quantity. Collapse only the same fruit identity,
        // not arbitrary matching display labels, receipts or treatment segments.
        lots = lots.GroupBy(x => (x.RoomId, Identity: RoomLotQcIdentity(x)?.LookupKey ?? x.InventoryKey))
            .Select(g => { var lot = g.First(); lot.CurrentBins = g.Sum(x => x.CurrentBins); return lot; }).ToList();
        var evidence = await LoadRoomExportEvidenceAsync(lots.Select(RoomLotQcIdentity)
            .Where(x => x is not null).Select(x => x!).DistinctBy(x => x.LookupKey).ToList(), cancellationToken);
        var exportLots = new List<RoomExportLot>();
        foreach (var lot in lots)
        {
            var key = RoomLotQcIdentity(lot)?.LookupKey ?? lot.InventoryKey;
            lot.QualityProfile = RoomQualityProfileMath.Combine([(key, lot.CurrentBins, profiles.GetValueOrDefault(key))]);
            var history = evidence.GetValueOrDefault(key);
            exportLots.Add(new(lot, history.Pressure?.Receiving)
            {
                EvidenceIdentity = key,
                Pressure = history.Pressure ?? new(),
                Inspections = history.Inspections ?? []
            });
        }
        foreach (var room in rooms)
        {
            if (lots.Where(x => x.RoomId == room.RoomId).Sum(x => x.CurrentBins) != (room.CurrentBinsCount ?? 0))
                throw new InvalidOperationException("Room summary and current lot quantities could not be reconciled. No export was created.");
        }
        await transaction.CommitAsync(cancellationToken);
        return new(asOf, scope, applied, rooms, exportLots);
    }
}
