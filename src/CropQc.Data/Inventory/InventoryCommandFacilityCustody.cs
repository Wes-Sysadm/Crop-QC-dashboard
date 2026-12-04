using System.Collections.Immutable;
using System.Text.Json;
using CropQc.Data.Entities;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

public sealed partial class InventoryCommandExecutor
{
    private async Task<ImmutableArray<InventoryCommandEffect>> ReconcileFacilityCustodyAsync(CropQcDbContext db,
        CanonicalProjectionFactory factory, InventoryCommand c, InventoryReceiptAvailabilityResult state,
        DateTimeOffset now, int attempt, CancellationToken ct)
    {
        var change = c.RoomReconciliation!;
        Require(state.Blocker == null && !state.Receipt.IsTransferReceipt && !state.Receipt.IsDeleted,
            state.Blocker ?? "Facility room reconciliation requires an active ordinary receipt.");
        var receipt = await db.Receipts.SingleAsync(r => r.Id == change.ReceiptId, ct);
        var before = ReceiptValues(receipt);
        var total = state.RoomQuantity + state.CustodyQuantity;
        var operation = new ReceiptInventoryOverride
        {
            Id = Guid.NewGuid(),
            Receipt = receipt,
            ActionType = change.Mode == "Hold" ? ReceiptFacilityCustodyProof.Hold : ReceiptFacilityCustodyProof.Place,
            OldReceiptBinCount = receipt.BinCount,
            NewReceiptBinCount = receipt.BinCount,
            InventoryDelta = 0,
            CurrentInventoryBefore = total,
            CurrentInventoryAfter = total,
            AdministratorUserId = c.ActorId,
            Reason = c.Reason,
            OperationKey = c.OperationKey,
            CreatedAt = now,
            BeforeReceiptSnapshotJson = before,
            AfterReceiptSnapshotJson = "{}",
            AffectedInventorySnapshotJson = JsonSerializer.Serialize(new { change, state.Allocations }, Json)
        };
        var effects = ImmutableArray.CreateBuilder<InventoryCommandEffect>();
        var loader = new InventoryEvidenceLoader(db);
        if (change.Mode == "Hold")
        {
            Require(change.Destination == null && change.SourceRoomId != null,
                "Select the existing receipt allocation whose room assignment is unresolved.");
            var allocations = state.Allocations.Where(a => a.Position.Location.Custody == InventoryCustody.Room
                && a.Position.Location.RoomId == change.SourceRoomId).ToArray();
            Require(allocations.Length > 0 && allocations.Select(a => a.Position.PositionKey).Distinct().Count() == 1,
                "One exact current receipt room allocation is required.");
            var position = allocations[0].Position; var room = position.Location.RoomId!.Value;
            Require(position.Location.WarehouseId == receipt.WarehouseId && await db.Rooms.AnyAsync(r => r.Id == room
                && r.IsActive && r.Warehouse.IsActive && !r.IsSealed, ct), "Unresolved-room assignment requires an active unsealed source room in the receipt's facility.");
            var evidence = (await loader.LoadAsync(new(receipt.WarehouseId, [room]), now, ct)).Positions.Single(p => p.Identity.Key == position.Identity.Key);
            var originFailure = await InventoryOriginGuard.ValidateAsync(db, [evidence], now, ct);
            Require(originFailure == null, originFailure ?? "Receipt origin is not proven.");
            await NormalizePositionAsync(db, factory, c, evidence, position, now, attempt, ct);
            var sources = (await db.TreatmentLineageSegments.Include(s => s.Applications).Where(s => s.RoomId == room
                && s.ReceiptId == receipt.Id && s.Disposition == "Current" && s.CurrentBins > 0).OrderBy(s => s.Id).ToArrayAsync(ct))
                .Where(s => s.IdentityKey == position.Identity.Key).ToArray();
            Require(sources.Sum(s => s.CurrentBins) == allocations.Sum(a => a.Slice.Quantity), "Exact receipt allocation changed.", InventoryCommandStatus.Stale);
            var balance = position.AuthoritativeQuantity;
            foreach (var source in sources)
            {
                var quantity = source.CurrentBins; var key = c.OperationKey + ":hold:" + source.Id;
                var debit = Ledger(c with { EffectiveAt = now }, position.Identity, receipt.WarehouseId, room, -quantity, balance, key, now);
                debit.AdjustmentType = ReceiptFacilityCustodyProof.Hold; debit.Receipt = receipt; debit.ReceiptInventoryOverride = operation;
                var move = Move(c with { EffectiveAt = now }, position.Identity, new(source, quantity), null, room, null, key, now, ReceiptFacilityCustodyProof.Hold);
                db.ReceiptFacilityCustodies.Add(new() { Override = operation, InventoryAdjustment = debit, Movement = move, Evidence = change.Evidence });
                source.CurrentBins = 0; CanonicalProjectionFactory.Retire(source, c.OperationKey, now);
                await db.SaveChangesAsync(ct);
                effects.Add(new(position.PositionKey, balance, balance - quantity, quantity, receipt.Id, [debit.Id], [move.Id]));
                balance -= quantity;
            }
        }
        else
        {
            var destination = change.Destination;
            Require(destination != null && change.SourceRoomId == null && destination.WarehouseId == receipt.WarehouseId
                && await db.Rooms.AnyAsync(r => r.Id == destination.RoomId && r.WarehouseId == destination.WarehouseId
                    && r.IsActive && r.Warehouse.IsActive && !r.IsSealed, ct), "Select an active unsealed room in the proven holding facility.");
            var holds = await db.ReceiptFacilityCustodies.WithEvidence().Where(h => h.Override.ReceiptId == receipt.Id).ToArrayAsync(ct);
            Require(holds.Length > 0 && holds.All(ReceiptFacilityCustodyProof.Valid), "Facility-held custody evidence is incomplete.");
            var remaining = holds.Where(h => ReceiptFacilityCustodyProof.Held(h) > 0).ToArray();
            Require(remaining.Length > 0 && remaining.Sum(ReceiptFacilityCustodyProof.Held) == state.Allocations
                .Where(a => a.Position.Location.Custody == InventoryCustody.ReceiptHeld).Sum(a => a.Slice.Quantity),
                "Select an exact supported facility-held allocation.");
            var identities = await CanonicalIdentityMap.LoadAsync(db, [receipt.Id], ct);
            InventoryIdentity Current(ReceiptFacilityCustody h) => identities.Resolve(InventoryEvidenceLoader.SegmentIdentity(h.Movement.SourceSegment!), receipt.Id).Current;
            var baseline = await loader.LoadAsync(new(destination!.WarehouseId, [destination.RoomId]), now, ct);
            foreach (var identity in remaining.Select(Current).DistinctBy(i => i.Key))
            {
                var existing = baseline.Positions.SingleOrDefault(p => p.Identity.Key == identity.Key)
                    ?? new InventoryPositionEvidence(identity, new(InventoryCustody.Room, destination.WarehouseId, destination.RoomId, "", ""),
                        0, 0, true, true, [], [], [], [], [], new("", "Serializable", []));
                await PrepareDestinationAsync(db, factory, c, existing, now, attempt, ct);
            }
            var balances = baseline.Positions.ToDictionary(p => p.Identity.Key, p => p.AuthoritativeQuantity);
            foreach (var hold in remaining)
            {
                var quantity = ReceiptFacilityCustodyProof.Held(hold); var source = hold.Movement.SourceSegment!;
                var identity = Current(hold);
                var appIds = source.Applications.Select(a => a.RoomTreatmentApplicationId).ToImmutableArray();
                var apps = (await db.RoomTreatmentApplications.Where(a => appIds.Contains(a.Id)).ToArrayAsync(ct))
                    .Select(a => new InventoryApplicationEvidence(a.Id, a.AppliedAt, a.ReversedAt, a.ReceiptId, a.RoomId) { RecordedAt = a.CreatedAt }).ToImmutableArray();
                var treatment = InventoryEffectiveTreatment.Read(hold.Movement.TreatmentSignatureSnapshot, hold.Movement.TreatmentStateSnapshot, appIds, apps);
                Require(treatment.State is "Untreated" or "Confirmed", "Held treatment membership cannot be proven.");
                var target = await factory.CurrentAsync(identity, destination.WarehouseId, destination.RoomId, treatment.Signature,
                    treatment.State, receipt.Id, treatment.ApplicationIds, now, ct);
                Credit(target, quantity, now);
                var key = c.OperationKey + ":place:" + hold.Id; var balance = balances.GetValueOrDefault(identity.Key);
                var credit = Ledger(c with { EffectiveAt = now }, identity, destination.WarehouseId, destination.RoomId, quantity, balance, key, now);
                credit.AdjustmentType = ReceiptFacilityCustodyProof.Place; credit.Receipt = receipt; credit.ReceiptInventoryOverride = operation;
                var move = Move(c with { EffectiveAt = now }, identity, new(source, quantity, treatment), target, null, destination.RoomId, key, now, ReceiptFacilityCustodyProof.Place);
                db.ReceiptFacilityPlacements.Add(new() { Custody = hold, Override = operation, InventoryAdjustment = credit, Movement = move, Evidence = change.Evidence });
                await db.SaveChangesAsync(ct);
                effects.Add(new($"facility-held:{hold.Id}", quantity, 0, quantity, receipt.Id, [credit.Id], [move.Id]));
                balances[identity.Key] = balance + quantity;
            }
            receipt.RoomId = destination.RoomId;
        }
        receipt.ConcurrencyVersion++; receipt.UpdatedAt = now;
        operation.AfterReceiptSnapshotJson = ReceiptValues(receipt); operation.ExpectedAdjustmentCount = effects.Sum(e => e.LedgerIds.Length); operation.IsComplete = true;
        AddAudit(db, c, "CanonicalReceiptFacilityCustody", operation.Id.ToString(), before,
            new { operation.AfterReceiptSnapshotJson, change.Mode, change.Evidence, PhysicalObservation = false }, now);
        await Stage("Movement", db, attempt, ct); await db.SaveChangesAsync(ct);
        var after = await new InventoryReceiptAvailability(db).ReadAsync(receipt.Id, ct);
        Require(after != null && after.Blocker == null && after.RoomQuantity + after.CustodyQuantity == total,
            "Facility reconciliation changed the supported receipt quantity, treatment or ancestry.");
        return effects.ToImmutable();
    }
}
