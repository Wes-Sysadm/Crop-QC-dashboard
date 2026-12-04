using System.Collections.Immutable;
using System.Text.Json;
using CropQc.Data.Entities;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

public sealed partial class InventoryCommandExecutor
{
    private async Task<ImmutableArray<InventoryCommandEffect>> ReconcileReceiptRoomAsync(CropQcDbContext db,
        CanonicalProjectionFactory factory, InventoryCommand c, DateTimeOffset now, int attempt, CancellationToken ct)
    {
        var change = c.RoomReconciliation;
        Require(c.Lines.IsEmpty && change != null && change.ReceiptId > 0
            && !string.IsNullOrWhiteSpace(change.Evidence) && change.Evidence.Length <= 2000,
            "Select the supported reconciliation and record its documentary or custody evidence.");
        var state = await new InventoryReceiptAvailability(db).ReadAsync(change!.ReceiptId, ct);
        Require(state != null && state.Receipt.ConcurrencyVersion == change.ExpectedVersion && state.Fingerprint == change.ExpectedFingerprint,
            "Receipt or custody changed after review. Refresh the reconciliation.", InventoryCommandStatus.Stale);
        if (change.Mode is "Hold" or "Place")
            return await ReconcileFacilityCustodyAsync(db, factory, c, state!, now, attempt, ct);
        Require(change.Mode == "QuantityPosting", "Select a supported room reconciliation operation.");
        var plan = await HistoricalReceiptRoomEvidence.ReadAsync(db, change.ReceiptId, ct);
        Require(plan != null && plan.Fingerprint == change.ReconciliationFingerprint,
            "The complete origin, quantity correction and current room chain no longer proves this reconciliation.", InventoryCommandStatus.Stale);
        var receipt = await db.Receipts.SingleAsync(r => r.Id == change.ReceiptId, ct);
        var identity = InventoryReceiptAvailability.ReceiptIdentity(state!.Receipt);
        Require(await db.Rooms.CountAsync(r => (r.Id == plan!.OriginalRoomId || r.Id == plan.CurrentRoomId)
            && r.WarehouseId == plan.WarehouseId && r.IsActive && r.Warehouse.IsActive, ct) == 2,
            "Both accounting locations must remain active in the proven facility.");
        // This settles the room posting of an earlier authorized reduction. It
        // is not a physical move or a new quantity correction and may be recorded
        // for already-held fruit in a sealed room under the owner-approved rule.
        var target = (await new InventoryEvidenceLoader(db).LoadAsync(new(plan!.WarehouseId, [plan.CurrentRoomId]), now, ct))
            .Positions.Single(p => p.Identity.Key == identity.Key);
        var resolved = InventoryAvailabilityResolver.Resolve(target, new(RequireExactReceipt: true, ReceiptId: receipt.Id));
        Require(resolved.IsOperable && resolved.AvailableQuantity == plan.FacilityQuantity + plan.CorrectionQuantity,
            "The receiving room no longer contains the exact supported receipt allocation.");
        await NormalizePositionAsync(db, factory, c, target, resolved, now, attempt, ct);
        var rows = (await db.TreatmentLineageSegments.Include(s => s.Applications).Where(s => s.RoomId == plan.CurrentRoomId
            && s.ReceiptId == receipt.Id && s.Disposition == "Current" && s.CurrentBins > 0).ToListAsync(ct))
            .Where(s => s.IdentityKey == identity.Key).OrderBy(s => s.Id).ToArray();
        Require(rows.Sum(s => s.CurrentBins) == target.AuthoritativeQuantity && rows.Select(s => s.TreatmentSignature).Distinct().Count() == 1,
            "Current receipt treatment allocation changed.", InventoryCommandStatus.Stale);
        var before = ReceiptValues(receipt);
        var operation = new ReceiptInventoryOverride
        {
            Id = Guid.NewGuid(),
            Receipt = receipt,
            ActionType = ReceiptRoomQuantityProof.Action,
            OldReceiptBinCount = receipt.BinCount,
            NewReceiptBinCount = receipt.BinCount,
            InventoryDelta = 0,
            CurrentInventoryBefore = plan.FacilityQuantity,
            CurrentInventoryAfter = plan.FacilityQuantity,
            AdministratorUserId = c.ActorId,
            Reason = c.Reason,
            OperationKey = c.OperationKey,
            CreatedAt = now,
            BeforeReceiptSnapshotJson = before,
            AfterReceiptSnapshotJson = "{}",
            AffectedInventorySnapshotJson = JsonSerializer.Serialize(new { Plan = plan, change.Evidence }, Json),
            ExpectedAdjustmentCount = 2
        };
        var compensation = Ledger(c, identity, plan.WarehouseId, plan.OriginalRoomId, plan.CorrectionQuantity,
            -plan.CorrectionQuantity, c.OperationKey + ":reconcile:cancel", now);
        var applied = Ledger(c, identity, plan.WarehouseId, plan.CurrentRoomId, -plan.CorrectionQuantity,
            target.AuthoritativeQuantity, c.OperationKey + ":reconcile:out", now);
        foreach (var leg in new[] { compensation, applied })
        {
            leg.AdjustmentType = ReceiptRoomQuantityProof.Action; leg.Receipt = receipt;
            leg.ReceiptInventoryOverride = operation; leg.AdjustmentAt = now;
        }
        db.RoomInventoryAdjustments.AddRange(compensation, applied);
        var moves = new List<TreatmentLineageMovement>(); var remaining = plan.CorrectionQuantity;
        foreach (var row in rows)
        {
            var quantity = Math.Min(row.CurrentBins, remaining); if (quantity == 0) break;
            var move = Move(c with { EffectiveAt = now }, identity, new(row, quantity), null, plan.CurrentRoomId, null,
                c.OperationKey + ":reconcile:out", now, ReceiptRoomQuantityProof.Action);
            moves.Add(move); row.CurrentBins -= quantity; row.ConcurrencyVersion++; row.UpdatedAt = now; remaining -= quantity;
        }
        Require(remaining == 0, "The correction exceeds the current receipt allocation.");
        db.TreatmentLineageMovements.AddRange(moves);
        receipt.ConcurrencyVersion++; receipt.UpdatedAt = now;
        operation.AfterReceiptSnapshotJson = ReceiptValues(receipt); operation.IsComplete = true;
        db.ReceiptRoomQuantityReconciliations.Add(new()
        {
            Id = operation.Id,
            Override = operation,
            OriginalAdjustmentId = plan.MispostedAdjustmentId,
            CompensationAdjustment = compensation,
            AppliedAdjustment = applied,
            Evidence = change.Evidence
        });
        AddAudit(db, c, "CanonicalReceiptRoomReconciled", operation.Id.ToString(), before,
            new { operation.AfterReceiptSnapshotJson, Plan = plan, change.Evidence, PhysicalMovement = false }, now);
        await Stage("Movement", db, attempt, ct); await db.SaveChangesAsync(ct);
        var after = await new InventoryReceiptAvailability(db).ReadAsync(receipt.Id, ct);
        Require(after != null && after.Blocker == null && after.RoomQuantity == plan.FacilityQuantity && after.CustodyQuantity == 0,
            "Room reconciliation lost quantity, ancestry or treatment proof.");
        Require(await PhysicalAsync(db, identity, plan.WarehouseId, plan.OriginalRoomId, ct) == 0
            && await PhysicalAsync(db, identity, plan.WarehouseId, plan.CurrentRoomId, ct) == plan.FacilityQuantity,
            "Room reconciliation did not preserve the authoritative facility quantity.");
        return [new(resolved.PositionKey, target.AuthoritativeQuantity, plan.FacilityQuantity, plan.CorrectionQuantity,
            receipt.Id, [compensation.Id, applied.Id], moves.Select(m => m.Id).ToImmutableArray())];
    }
}
