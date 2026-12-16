using CropQc.Data;
using CropQc.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Web.Services;

// ADR-010 fences the entire Receipts table after the first reconciliation.
// Identify only these non-posting writes. Never grant canonical command access.
internal static class ReceiptEvidenceWriter
{
    internal static async Task SaveAsync(CropQcDbContext db, Receipt receipt, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql())
        {
            await db.SaveChangesAsync(ct);
            return;
        }

        var entry = db.Entry(receipt);
        var sample = SampleReceiptCorrection.IsSample(receipt.ReceiptType) && !receipt.IsTransferReceipt;
        var pendingTransfer = receipt.ReceiptType == "Truck receipt" && receipt.IsTransferReceipt;
        var creating = entry.State == EntityState.Added && (sample || pendingTransfer);
        var correcting = entry.State == EntityState.Modified && sample
            && entry.Property(x => x.ReceiptType).OriginalValue == receipt.ReceiptType
            && !entry.Property(x => x.IsTransferReceipt).OriginalValue;
        var related = db.ChangeTracker.Entries()
            .Where(e => e.Entity != receipt && e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToArray();
        var creationOnly = creating && (sample ? related.Length == 0
            : related.Length > 0 && related.All(e => e.State == EntityState.Added
                && e.Entity is ReceiptVarietyLine line && receipt.VarietyLines.Contains(line)));
        var correctionOnly = correcting && related is
            [{ State: EntityState.Added, Entity: AuditLog { Action: "CorrectSample", EntityName: "SampleReceiptCorrection" } }];
        if (db.Database.CurrentTransaction == null || receipt.IsDeleted || receipt.TransferCompletedAt != null
            || !(creationOnly || correctionOnly))
            throw new InvalidOperationException("Expected one non-posting receipt creation or audited sample correction.");

        await db.Database.ExecuteSqlRawAsync("SELECT set_config('cropqc.room_reconciliation_writer', 'historical-receipt-v1', true)", ct);
        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT set_config('cropqc.room_reconciliation_writer', '', true)", ct);
    }
}
