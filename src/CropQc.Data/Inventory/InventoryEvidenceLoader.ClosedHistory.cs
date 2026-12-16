using System.Collections.Immutable;
using System.Text.Json;
using CropQc.Data.Entities;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

public sealed partial class InventoryEvidenceLoader
{
    // Only the two independently discharged legacy shapes below qualify. A zero
    // running balance alone is never a boundary. Keep the original rows in scope
    // for origin validation, diagnostics, fingerprints and receipt-specific reads.
    private async Task<InventoryEvidenceBatch> IncludeClosedHistoryAsync(InventoryEvidenceBatch batch,
        List<RoomInventoryAdjustment> rows, IReadOnlyDictionary<long, Receipt> receipts, DateTimeOffset asOf, string consistency, CancellationToken ct)
    {
        var index = rows.ToDictionary(x => x.Id);
        var candidates = batch.Positions.Where(p => p.IdentityVerified && p.Ledger.Any(l =>
            !l.ExactIdentity || l.Kind == "ReceiptAdminOverride" && l.Quantity > 0))
            .Select(p => (Position: p, Prefix: p.Ledger.OrderBy(l => l.RecordedAt).ThenBy(l => l.Id)
                .TakeWhile(l => l.Quantity > 0).ToArray(), Exit: p.Ledger.OrderBy(l => l.RecordedAt).ThenBy(l => l.Id)
                .FirstOrDefault(l => l.Quantity < 0)))
            .Where(x => x.Exit is { Kind: "TransferOut" } && index[x.Exit.Id].RoomTransferId != null
                && x.Prefix.Length > 0 && x.Prefix.Sum(l => (long)l.Quantity) == -x.Exit.Quantity
                && x.Prefix.Any(l => !l.ExactIdentity || l.Kind == "ReceiptAdminOverride")).ToArray();
        if (candidates.Length == 0) return batch;
        var transfers = candidates.Select(x => index[x.Exit!.Id].RoomTransferId!.Value).Distinct().ToArray();
        var receiptIds = candidates.SelectMany(x => x.Prefix).Select(x => x.ReceiptId ?? -1).Distinct().ToArray();
        var parents = await Bounded(db.RoomTransfers.AsNoTracking().Where(t => transfers.Contains(t.Id)
            || transfers.Contains(t.ReversesRoomTransferId ?? -1) || transfers.Contains(t.CorrectsRoomTransferId ?? -1)), ct);
        var revisions = await Bounded(db.ReceiptInventoryOverrides.AsNoTracking().Where(x => receiptIds.Contains(x.ReceiptId)), ct);
        var keys = revisions.Select(x => x.Id.ToString()).ToArray();
        var changes = revisions.Select(x => x.Id).ToArray();
        var audits = keys.Length == 0 ? [] : await Bounded(db.AuditLogs.AsNoTracking().Where(a =>
            a.EntityName == nameof(ReceiptInventoryOverride) && keys.Contains(a.EntityKey)), ct);
        var legs = await Bounded(db.RoomInventoryAdjustments.AsNoTracking().Where(l => transfers.Contains(l.RoomTransferId ?? -1)
            || receiptIds.Contains(l.ReceiptId ?? -1) && l.AdjustmentType == "ReceiptAdd"
            || changes.Contains(l.ReceiptInventoryOverrideId ?? Guid.Empty)), ct);
        var departures = await Bounded(db.TreatmentLineageMovements.AsNoTracking()
            .Where(m => transfers.Contains(m.RoomTransferId ?? -1)), ct);
        var proved = new Dictionary<string, InventoryPositionEvidence>();
        foreach (var (p, prefix, exit) in candidates)
        {
            var debit = index[exit!.Id];
            var t = parents.SingleOrDefault(t => t.Id == debit.RoomTransferId);
            if (t == null || t.IsReversed || t.ReversedAt != null || t.ReversesRoomTransferId != null || t.CorrectsRoomTransferId != null
                || parents.Any(x => x.ReversesRoomTransferId == t.Id || x.CorrectsRoomTransferId == t.Id)
                || t.BinCount != -exit.Quantity || t.SourceRoomId != debit.RoomId || t.SourceWarehouseId != debit.WarehouseId
                || t.SourceRoomId == t.DestinationRoomId || t.CreatedAt > asOf || t.TransferredAt > asOf
                || t.CropYear != p.Identity.CropYear || t.FruitProfileId != p.Identity.FruitProfileId || N(t.LotNumber) != N(p.Identity.Lot)
                || prefix.Any(l => l.At > t.TransferredAt || l.RecordedAt > debit.CreatedAt)
                || p.Ledger.Except(prefix).Any(l => l.Id != exit.Id && (!l.ExactIdentity || l.At <= t.TransferredAt
                    || l.RecordedAt <= debit.CreatedAt || l.ReceiptId != null && prefix.Any(a => a.ReceiptId == l.ReceiptId)))
                || p.Applications.Any(a => a.ReceiptId != null && prefix.Any(l => l.ReceiptId == a.ReceiptId)
                    || a.RoomId == debit.RoomId && a.AppliedAt >= prefix.Min(l => l.At) && a.AppliedAt <= t.TransferredAt)) continue;
            var pair = legs.Where(l => l.RoomTransferId == t.Id).ToArray();
            if (pair.Length != 2 || !pair.Any(l => l.Id == debit.Id)
                || !pair.Any(l => l.RoomId == t.DestinationRoomId && l.WarehouseId == t.DestinationWarehouseId
                    && l.ChangeAmount == t.BinCount && l.AdjustmentType == "TransferIn" && l.ReceiptId == debit.ReceiptId)
                || pair.Any(l => l.AdjustmentAt != t.TransferredAt || l.CreatedAt < t.CreatedAt || l.CreatedAt > asOf
                    || l.CropYear != t.CropYear || l.FruitProfileId != t.FruitProfileId || N(l.LotNumber) != N(t.LotNumber)
                    || l.GrowerLotId != t.GrowerLotId || l.ReceiptInventoryOverrideId != null)) continue;
            var adds = prefix.Where(l => l.Kind == "ReceiptAdd").ToArray();
            if (adds.Length == 0 || adds.Any(l => l.ReceiptId == null
                || !receipts.TryGetValue(l.ReceiptId.Value, out var receipt) || receipt.IsTestData || receipt.ReceiptType != "Truck receipt"
                || receipt.CropYear != t.CropYear || receipt.FruitProfileId != t.FruitProfileId || receipt.GrowerLotId != t.GrowerLotId
                || N(receipt.LotCode) != N(t.LotNumber) || receipt.WarehouseId != debit.WarehouseId || receipt.RoomId != debit.RoomId
                || legs.Count(r => r.AdjustmentType == "ReceiptAdd" && r.ReceiptId == l.ReceiptId) != 1
                || !p.Receipts.Any(r => r.Id == l.ReceiptId && !r.IsDeleted && !r.IsTransferReceipt
                    && (r.OriginalQuantity ?? r.Quantity) == l.Quantity))) continue;
            var moves = departures.Where(m => m.RoomTransferId == t.Id).ToArray();
            var edits = revisions.Where(r => adds.Any(l => l.ReceiptId == r.ReceiptId)).ToArray();
            AuditLog[] proof = [];
            if (!exit.ExactIdentity)
            {
                var origin = index[adds[0].Id];
                if (prefix.Length != 1 || adds[0].ExactIdentity || origin.GrowerLotId != null || t.GrowerLotId != null
                    || origin.CropYear != t.CropYear || origin.FruitProfileId != t.FruitProfileId || origin.WarehouseId != debit.WarehouseId
                    || origin.ReceiptId != debit.ReceiptId || moves.Length != 0 || edits.Length != 0
                    || p.Movements.Any(m => m.At <= t.TransferredAt || m.ReceiptId == origin.ReceiptId)
                    || p.Projections.Any(s => s.Quantity > 0 && (s.ReceiptId == origin.ReceiptId || s.CreatedAt <= debit.CreatedAt))) continue;
            }
            else
            {
                // The additional quantity has no independently known prior
                // treatment. Require a complete explicit untreated exit before
                // any possible return. Never synthesize a treatment for the delta.
                var delta = prefix.Last();
                if (prefix.Length != adds.Length + 1 || delta.Kind != "ReceiptAdminOverride" || prefix.Any(l => !l.ExactIdentity)
                    || edits.Length != 1 || !adds.Any(l => l.ReceiptId == delta.ReceiptId && l.Quantity == edits[0].OldReceiptBinCount)
                    || legs.Count(l => l.ReceiptInventoryOverrideId == edits[0].Id) != 1
                    || moves.Length == 0 || moves.Sum(m => (long)m.BinCount) != t.BinCount
                    || moves.Any(m => m.SourceRoomId != debit.RoomId || m.DestinationRoomId != t.DestinationRoomId
                        || m.SourceSegmentId == null || m.DestinationSegmentId == null || m.BinCount <= 0 || m.ReceiptId != null
                        || m.MovementType != "Transfer" || m.OccurredAt != t.TransferredAt || m.CreatedAt > asOf
                        || m.TreatmentSignatureSnapshot != "u" || m.TreatmentStateSnapshot != "Untreated"
                        || !p.Movements.Any(x => x.Id == m.Id && x.ExactIdentity && x.Outgoing && x.ReversesId == null))
                    || p.Movements.Any(m => moves.Any(d => m.ReversesId == d.Id)
                        || m.At <= t.TransferredAt && !moves.Any(d => d.Id == m.Id))) continue;
                proof = audits.Where(a => a.EntityKey == edits[0].Id.ToString()).ToArray();
                if (!AuditedIncrement(edits[0], index[delta.Id], proof)) continue;
            }
            var closed = prefix.Append(exit).Select(l => l.Id).ToImmutableHashSet();
            proved[p.Watermark.Fingerprint] = p with
            {
                ClosedLedgerIds = closed,
                Watermark = Watermark(new
                {
                    p.Watermark.Fingerprint,
                    t,
                    Pair = pair.OrderBy(l => l.Id),
                    Moves = moves.OrderBy(m => m.Id),
                    edits,
                    proof
                }, consistency, p.Watermark.Versions)
            };
        }
        return new(batch.Positions.Select(p => proved.GetValueOrDefault(p.Watermark.Fingerprint, p)).ToImmutableArray(),
            batch.RowsLoaded + parents.Count + legs.Count + revisions.Count + audits.Count + departures.Count);
    }

    private static bool AuditedIncrement(ReceiptInventoryOverride r, RoomInventoryAdjustment l, AuditLog[] proof)
    {
        if (!r.IsComplete || r.ActionType != ReceiptInventoryOverrideActionTypes.QuantityCorrection || r.ExpectedAdjustmentCount != 1
            || r.Id != l.ReceiptInventoryOverrideId || r.ReceiptId != l.ReceiptId || r.InventoryDelta != l.ChangeAmount
            || r.NewReceiptBinCount - r.OldReceiptBinCount != r.InventoryDelta || r.CurrentInventoryAfter - r.CurrentInventoryBefore != r.InventoryDelta
            || r.AdministratorUserId != l.CreatedByUserId || r.CreatedAt != l.CreatedAt || l.AdjustmentAt != r.CreatedAt
            || string.IsNullOrWhiteSpace(r.OperationKey) || string.IsNullOrWhiteSpace(r.Reason)
            || proof.Length != 1 || proof[0].Action != r.ActionType || proof[0].UserId != r.AdministratorUserId
            || proof[0].CreatedAt != r.CreatedAt || proof[0].BeforeValuesJson != r.BeforeReceiptSnapshotJson) return false;
        try
        {
            using var before = JsonDocument.Parse(r.BeforeReceiptSnapshotJson);
            using var after = JsonDocument.Parse(r.AfterReceiptSnapshotJson);
            using var audit = JsonDocument.Parse(proof[0].AfterValuesJson!);
            var a = audit.RootElement;
            var legs = a.GetProperty("ledgerAdjustments");
            return Matches(before.RootElement, r.OldReceiptBinCount) && Matches(after.RootElement, r.NewReceiptBinCount)
                && a.GetProperty("afterReceiptSnapshotJson").GetString() == r.AfterReceiptSnapshotJson
                && a.GetProperty("inventoryDelta").GetInt32() == r.InventoryDelta
                && legs.GetArrayLength() == 1 && legs[0].GetProperty("changeAmount").GetInt32() == l.ChangeAmount
                && legs[0].GetProperty("roomId").GetInt32() == l.RoomId && legs[0].GetProperty("warehouseId").GetInt32() == l.WarehouseId
                && legs[0].GetProperty("newBinCount").GetInt32() == l.NewBinCount;
            bool Matches(JsonElement e, int bins) => e.GetProperty("id").GetInt64() == r.ReceiptId
                && e.GetProperty("binCount").GetInt32() == bins && e.GetProperty("roomId").GetInt32() == l.RoomId
                && e.GetProperty("warehouseId").GetInt32() == l.WarehouseId && e.GetProperty("cropYear").GetInt32() == l.CropYear
                && e.GetProperty("growerLotId").GetInt32() == l.GrowerLotId && e.GetProperty("fruitProfileId").GetInt32() == l.FruitProfileId
                && !e.GetProperty("isDeleted").GetBoolean();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentNullException or FormatException) { return false; }
    }
}
