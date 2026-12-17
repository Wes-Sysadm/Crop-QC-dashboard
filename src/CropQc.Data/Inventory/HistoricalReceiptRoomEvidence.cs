using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

public sealed record HistoricalReceiptRoomPlan(long ReceiptId, long MispostedAdjustmentId,
    int WarehouseId, int OriginalRoomId, int CurrentRoomId, int CorrectionQuantity,
    int FacilityQuantity, string Fingerprint, ImmutableArray<long> LedgerIds,
    ImmutableArray<long> MovementIds);

/// <summary>Read-only diagnosis of a complete receipt chain with a quantity
/// reduction posted to a depleted room. A plan is not repair authorization.</summary>
public static class HistoricalReceiptRoomEvidence
{
    public static async Task<HistoricalReceiptRoomPlan?> ReadAsync(CropQcDbContext db, long receiptId, CancellationToken ct)
    {
        var receipt = await db.Receipts.AsNoTracking().Include(r => r.FruitProfile).SingleOrDefaultAsync(r => r.Id == receiptId, ct);
        if (receipt == null || receipt.IsDeleted || receipt.IsTransferReceipt || receipt.ReceiptType != "Truck receipt"
            || receipt.GrowerLotId == null || receipt.BinCount <= 0) return null;
        var identity = InventoryReceiptAvailability.ReceiptIdentity(receipt);
        var rows = await db.RoomInventoryAdjustments.AsNoTracking().Where(l => l.CropYear == receipt.CropYear
            && l.GrowerLotId == receipt.GrowerLotId && l.FruitProfileId == receipt.FruitProfileId)
            .OrderBy(l => l.Id).Take(InventoryEvidenceLoader.MaximumEvidenceRowsPerTable + 1).ToArrayAsync(ct);
        if (rows.Length == 0 || rows.Length > InventoryEvidenceLoader.MaximumEvidenceRowsPerTable
            || rows.Any(l => l.WarehouseId != receipt.WarehouseId || l.ReceiptId != null && l.ReceiptId != receiptId
                || l.AdjustmentType is not ("ReceiptAdd" or "TransferOut" or "TransferIn" or "ReceiptAdminOverride"))
            || rows.Count(l => l.AdjustmentType == "ReceiptAdd") != 1
            || rows.Single(l => l.AdjustmentType == "ReceiptAdd").ReceiptId != receiptId
            || rows.Sum(l => (long)l.ChangeAmount) != receipt.BinCount) return null;
        var batch = await new InventoryEvidenceLoader(db).LoadAsync(new(receipt.WarehouseId,
            rows.Select(l => l.RoomId).Distinct().ToImmutableArray()), DateTimeOffset.UtcNow, ct);
        var positions = batch.Positions.Where(p => p.Identity.Key == identity.Key).ToArray();
        var negative = positions.Where(p => p.AuthoritativeQuantity < 0).ToArray();
        var positive = positions.Where(p => p.AuthoritativeQuantity > 0).ToArray();
        if (negative.Length != 1 || positive.Length != 1) return null;
        var source = negative[0]; var destination = positive[0];
        var debits = source.Ledger.Where(l => l.Kind == "ReceiptAdminOverride" && l.Quantity == source.AuthoritativeQuantity
            && l.ReceiptId == receiptId).ToArray();
        if (debits.Length != 1) return null;
        var debit = debits[0];
        var revisions = await ReceiptRevisionEvidenceValidator.EvaluateAsync(db, source, ct);
        if (revisions.Length != 1 || !revisions[0].CorrectionChainValid) return null;
        var sourceReplay = InventoryEventReplay.Replay(source with
        {
            Ledger = source.Ledger.Remove(debit),
            AuthoritativeQuantity = 0,
            Projections = []
        });
        var targetReplay = InventoryEventReplay.Replay(destination);
        if (!sourceReplay.QuantityConserved || !sourceReplay.UnresolvedEvents.IsEmpty || !sourceReplay.Cohorts.IsEmpty
            || !targetReplay.QuantityConserved || !targetReplay.UnresolvedEvents.IsEmpty
            || targetReplay.Cohorts.Any(c => c.ReceiptId != receiptId || c.State is not ("Untreated" or "Confirmed"))
            || targetReplay.Cohorts.Select(c => (c.Signature, c.State)).Distinct().Count() != 1
            || destination.AuthoritativeQuantity + debit.Quantity != receipt.BinCount) return null;
        // Every relevant room must participate in the proof, including depleted
        // intermediate rooms. Their raw ledger must reconcile without projections.
        if (positions.Where(p => p != source).Any(p =>
        {
            var replay = InventoryEventReplay.Replay(p);
            return !replay.QuantityConserved || !replay.UnresolvedEvents.IsEmpty;
        })) return null;
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            receipt.Id,
            receipt.ConcurrencyVersion,
            receipt.BinCount,
            receipt.UpdatedAt,
            rows,
            revisions,
            Positions = positions.OrderBy(p => p.Location.RoomId).Select(p => p.Watermark.Fingerprint)
        })));
        return new(receiptId, debit.Id, receipt.WarehouseId, source.Location.RoomId!.Value, destination.Location.RoomId!.Value,
            -debit.Quantity, receipt.BinCount, fingerprint, rows.Select(l => l.Id).ToImmutableArray(),
            positions.SelectMany(p => p.Movements).Select(m => m.Id).Distinct().Order().ToImmutableArray());
    }
}
