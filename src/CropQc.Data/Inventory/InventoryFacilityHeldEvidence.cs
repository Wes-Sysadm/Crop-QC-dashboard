using System.Collections.Immutable;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

public sealed partial class InventoryEvidenceLoader
{
    private async Task<InventoryEvidenceBatch> LoadFacilityHeldAsync(InventoryScope scope, DateTimeOffset asOf, string consistency, CancellationToken ct)
    {
        var rooms = scope.RoomIds.IsDefaultOrEmpty ? null : scope.RoomIds.ToArray();
        var records = await Bounded(db.ReceiptFacilityCustodies.AsNoTracking().WithEvidence().Where(x =>
            (scope.WarehouseId == null || x.InventoryAdjustment.WarehouseId == scope.WarehouseId)
            && (scope.CustodyRecordId == null || x.Override.ReceiptId == scope.CustodyRecordId)
            && (rooms == null || rooms.Contains(x.InventoryAdjustment.RoomId) || rooms.Contains(x.Override.Receipt.RoomId))), ct);
        if (records.Count == 0) return new([], 0);
        var receiptIds = records.Select(r => r.Override.ReceiptId).Distinct().ToArray();
        var identities = await CanonicalIdentityMap.LoadAsync(db, receiptIds, ct);
        var applicationIds = records.SelectMany(r => r.Movement.SourceSegment?.Applications.Select(a => a.RoomTreatmentApplicationId) ?? []).Distinct().ToArray();
        var apps = (await Bounded(db.RoomTreatmentApplications.AsNoTracking().Where(a => applicationIds.Contains(a.Id)), ct))
            .Select(a => new InventoryApplicationEvidence(a.Id, a.AppliedAt, a.ReversedAt, a.ReceiptId, a.RoomId) { RecordedAt = a.CreatedAt }).ToImmutableArray();
        var result = ImmutableArray.CreateBuilder<InventoryPositionEvidence>();
        foreach (var group in records.Where(r => r.Movement.SourceSegment != null).GroupBy(r => new
        {
            r.Override.ReceiptId,
            r.InventoryAdjustment.WarehouseId,
            Identity = identities.Resolve(Identity(r.Movement.SourceSegment!), r.Override.ReceiptId).Current
        }))
        {
            var identity = group.Key.Identity; var receipt = group.First().Override.Receipt;
            var relevantApps = apps.Where(a => group.Any(r => r.Movement.SourceSegment!.Applications.Any(link => link.RoomTreatmentApplicationId == a.Id))).ToImmutableArray();
            var projections = group.Select(r =>
            {
                var source = r.Movement.SourceSegment!;
                var original = Identity(source);
                var membership = source.Applications.Select(a => a.RoomTreatmentApplicationId).ToImmutableArray();
                var treatment = InventoryEffectiveTreatment.Read(r.Movement.TreatmentSignatureSnapshot, r.Movement.TreatmentStateSnapshot, membership, relevantApps);
                return Projection(source, original, source.WarehouseId) with
                {
                    Quantity = ReceiptFacilityCustodyProof.Held(r),
                    Disposition = "Current",
                    RetiredQuantity = null,
                    Signature = treatment.Signature,
                    State = treatment.State,
                    ApplicationIds = treatment.ApplicationIds,
                    ReceiptId = r.Override.ReceiptId,
                    CustodyTreatment = new(Movement(r.Movement, original, source.RoomId) with { Parent = $"facility-held:{r.Id}" },
                        source.TreatmentSignature, source.TreatmentState, source.ReceiptId, membership)
                };
            }).ToImmutableArray();
            var valid = group.All(ReceiptFacilityCustodyProof.Valid);
            result.Add(new(identity, new(InventoryCustody.ReceiptHeld, group.Key.WarehouseId, null, "", "Facility held — room unresolved", receipt.Id),
                projections.Sum(p => p.Quantity), 0, identity.IsComplete, valid, [], projections, [], [Receipt(receipt, identity)], relevantApps,
                Watermark(new
                {
                    Records = group.Select(r => new
                    {
                        r.Id,
                        r.OverrideId,
                        r.MovementId,
                        r.InventoryAdjustmentId,
                        r.Evidence,
                        Held = ReceiptFacilityCustodyProof.Held(r),
                        Valid = ReceiptFacilityCustodyProof.Valid(r),
                        Placements = r.Placements.Select(p => new { p.Id, p.OverrideId, p.InventoryAdjustmentId, p.MovementId, p.Evidence })
                    }),
                    projections,
                    receipt.ConcurrencyVersion
                }, consistency, []),
                group.Any(r => r.Override.CreatedAt > asOf || r.Placements.Any(p => p.Override.CreatedAt > asOf)),
                group.Select(r => new InventoryEvidenceReference("ReceiptFacilityCustody", r.Id.ToString())).ToImmutableArray()));
        }
        return new(result.ToImmutable(), records.Count + apps.Length);
    }
}
