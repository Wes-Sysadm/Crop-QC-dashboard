using CropQc.Data.Entities;
using CropQc.Data.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Web.Services;

public sealed partial class InventoryConservationReportService
{
    private static bool IsRoomReconciliationMovement(string kind) => kind is ReceiptRoomQuantityProof.Action
        or ReceiptFacilityCustodyProof.Hold or ReceiptFacilityCustodyProof.Place;

    private async Task<(IReadOnlyList<Guid> Invalid, long Held)> ValidateRoomReconciliationsAsync(
        IReadOnlyList<RoomInventoryAdjustment> rows, CancellationToken ct)
    {
        var quantities = await db.ReceiptRoomQuantityReconciliations.AsNoTracking().WithEvidence().ToArrayAsync(ct);
        var custody = await db.ReceiptFacilityCustodies.AsNoTracking().WithEvidence().ToArrayAsync(ct);
        var parents = await db.ReceiptInventoryOverrides.AsNoTracking().Where(p => p.ActionType == ReceiptRoomQuantityProof.Action
            || p.ActionType == ReceiptFacilityCustodyProof.Hold || p.ActionType == ReceiptFacilityCustodyProof.Place).ToArrayAsync(ct);
        var ids = parents.Select(p => p.Id.ToString()).ToArray();
        var audits = await db.AuditLogs.AsNoTracking().Where(a => a.EntityName == "CanonicalInventory" && ids.Contains(a.EntityKey)).ToArrayAsync(ct);
        var keys = parents.Select(p => p.OperationKey).ToArray();
        var commands = await db.InventoryCommands.AsNoTracking().Where(c => keys.Contains(c.OperationKey)).ToArrayAsync(ct);
        var invalid = new HashSet<Guid>();
        foreach (var parent in parents)
        {
            var legs = rows.Where(r => r.ReceiptInventoryOverrideId == parent.Id).ToArray();
            var audit = audits.Where(a => a.EntityKey == parent.Id.ToString()
                && a.Action == (parent.ActionType == ReceiptRoomQuantityProof.Action ? "CanonicalReceiptRoomReconciled" : "CanonicalReceiptFacilityCustody")).ToArray();
            var covered = parent.ActionType == ReceiptRoomQuantityProof.Action
                ? quantities.Where(q => q.Id == parent.Id && ReceiptRoomQuantityProof.Valid(q)).SelectMany(q => new[] { q.CompensationAdjustmentId, q.AppliedAdjustmentId }).ToArray()
                : parent.ActionType == ReceiptFacilityCustodyProof.Hold
                    ? custody.Where(h => h.OverrideId == parent.Id && ReceiptFacilityCustodyProof.Valid(h)).Select(h => h.InventoryAdjustmentId).ToArray()
                    : custody.Where(ReceiptFacilityCustodyProof.Valid).SelectMany(h => h.Placements).Where(p => p.OverrideId == parent.Id).Select(p => p.InventoryAdjustmentId).ToArray();
            if (!parent.IsComplete || parent.InventoryDelta != 0 || parent.OldReceiptBinCount != parent.NewReceiptBinCount
                || parent.CurrentInventoryBefore != parent.CurrentInventoryAfter || string.IsNullOrWhiteSpace(parent.Reason)
                || parent.ExpectedAdjustmentCount == 0 || legs.Length != parent.ExpectedAdjustmentCount
                || !legs.Select(l => l.Id).Order().SequenceEqual(covered.Order()) || legs.Any(l => l.AdjustmentType != parent.ActionType)
                || audit.Length != 1 || audit[0].CreatedAt != parent.CreatedAt || audit[0].UserId != parent.AdministratorUserId
                || await ReceiptRoomReconciliationReadiness.VerifyAsync(db, parent, legs,
                    commands.SingleOrDefault(c => c.OperationKey == parent.OperationKey), ct) != null)
                invalid.Add(parent.Id);
        }
        foreach (var row in rows.Where(r => IsRoomReconciliationMovement(r.AdjustmentType)
            && !parents.Any(p => p.Id == r.ReceiptInventoryOverrideId))) invalid.Add(row.ReceiptInventoryOverrideId ?? Guid.Empty);
        foreach (var record in quantities.Where(q => !ReceiptRoomQuantityProof.Valid(q))) invalid.Add(record.Id);
        foreach (var hold in custody.Where(h => !ReceiptFacilityCustodyProof.Valid(h))) invalid.Add(hold.OverrideId);
        var movements = await db.TreatmentLineageMovements.AsNoTracking().Where(m => m.MovementType == ReceiptRoomQuantityProof.Action
            || m.MovementType == ReceiptFacilityCustodyProof.Hold || m.MovementType == ReceiptFacilityCustodyProof.Place).ToArrayAsync(ct);
        if (movements.Any(m => !parents.Any(p => p.ActionType == m.MovementType
            && m.OperationKey.StartsWith(p.OperationKey + ":", StringComparison.Ordinal)))) invalid.Add(Guid.Empty);
        return (invalid.Order().ToArray(), custody.Sum(h => (long)ReceiptFacilityCustodyProof.Held(h)));
    }
}
