using System.Collections.Immutable;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

public sealed partial class InventoryEvidenceLoader
{
    private async Task<InventoryEvidenceBatch> IncludeRoomReconciliationAsync(InventoryEvidenceBatch batch,
        DateTimeOffset asOf, string consistency, CancellationToken ct)
    {
        // A relationship can affect a loaded position only through one of its
        // immutable reconciliation legs. Ordinary positions need no extra read.
        if (!batch.Positions.Any(p => p.Ledger.Any(l => l.Kind == ReceiptRoomQuantityProof.Action))) return batch;
        var ids = batch.Positions.SelectMany(p => p.Ledger).Select(l => l.Id).ToArray();
        var records = await Bounded(db.ReceiptRoomQuantityReconciliations.AsNoTracking().WithEvidence()
            .Where(x => ids.Contains(x.OriginalAdjustmentId) || ids.Contains(x.CompensationAdjustmentId) || ids.Contains(x.AppliedAdjustmentId)), ct);
        return new(batch.Positions.Select(p =>
        {
            var relevant = records.Where(r => p.Ledger.Any(l => l.Id == r.OriginalAdjustmentId
                || l.Id == r.CompensationAdjustmentId || l.Id == r.AppliedAdjustmentId)).ToArray();
            if (relevant.Length == 0) return p;
            var valid = relevant.Where(r => r.Override.CreatedAt <= asOf && ReceiptRoomQuantityProof.Valid(r)).ToArray();
            return p with
            {
                CompensatedLedgerIds = valid.SelectMany(r => new[] { r.OriginalAdjustmentId, r.CompensationAdjustmentId })
                    .Where(id => p.Ledger.Any(l => l.Id == id)).ToImmutableArray(),
                CustodyVerified = p.CustodyVerified && valid.Length == relevant.Length,
                IdentityCorrections = p.IdentityCorrections.Concat(valid.Select(r => new InventoryEvidenceReference("ReceiptRoomQuantityReconciliation", r.Id.ToString()))).ToImmutableArray(),
                Watermark = Watermark(new
                {
                    p.Watermark.Fingerprint,
                    Reconciliations = relevant.Select(r => new
                    {
                        r.Id,
                        r.OriginalAdjustmentId,
                        r.CompensationAdjustmentId,
                        r.AppliedAdjustmentId,
                        r.Evidence,
                        Valid = ReceiptRoomQuantityProof.Valid(r),
                        r.Override.CreatedAt
                    })
                }, consistency, p.Watermark.Versions)
            };
        }).ToImmutableArray(), batch.RowsLoaded + records.Count);
    }
}
