using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CropQc.Data.Entities;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

public static class ReceiptRoomReconciliationReadiness
{
    public static bool Handles(string action) => action is ReceiptRoomQuantityProof.Action or ReceiptFacilityCustodyProof.Hold or ReceiptFacilityCustodyProof.Place;

    public static async Task<string?> VerifyAsync(CropQcDbContext db, ReceiptInventoryOverride parent,
        IReadOnlyCollection<RoomInventoryAdjustment> legs, InventoryCommandRecord? record, CancellationToken ct)
    {
        const string error = "Receipt room reconciliation lacks matching immutable custody, command, ledger, movement or audit evidence.";
        try
        {
            if (record == null || !parent.IsComplete || parent.InventoryDelta != 0 || parent.OldReceiptBinCount != parent.NewReceiptBinCount
                || parent.CurrentInventoryBefore != parent.CurrentInventoryAfter || legs.Count != parent.ExpectedAdjustmentCount || legs.Count == 0
                || record.OperationKey != parent.OperationKey || record.ActorId != parent.AdministratorUserId || record.CommittedAt != parent.CreatedAt
                || record.IntentHash != Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(record.IntentJson)))) return error;
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { RespectRequiredConstructorParameters = true };
            var intent = JsonSerializer.Deserialize<InventoryCommand>(record.IntentJson, json)!;
            var result = JsonSerializer.Deserialize<InventoryCommandResult>(record.ResultJson, json)!;
            var change = intent.RoomReconciliation;
            if (intent.Kind != InventoryCommandKind.ReconcileReceiptRoom || !intent.Lines.IsEmpty || change == null
                || change.ReceiptId != parent.ReceiptId || intent.OperationKey != parent.OperationKey || intent.ActorId != parent.AdministratorUserId
                || intent.Reason != parent.Reason || string.IsNullOrWhiteSpace(change.Evidence) || string.IsNullOrWhiteSpace(change.ExpectedFingerprint)
                || result.OperationKey != parent.OperationKey || result.Status != InventoryCommandStatus.Committed
                || !result.Effects.SelectMany(e => e.LedgerIds).Order().SequenceEqual(legs.Select(l => l.Id).Order())
                || legs.Any(l => l.ReceiptId != parent.ReceiptId || l.ReceiptInventoryOverrideId != parent.Id
                    || l.AdjustmentType != parent.ActionType || l.InventoryInvariantVersion != InventoryLedgerKinds.CanonicalCommandInvariantVersion
                    || l.CreatedAt != parent.CreatedAt || l.AdjustmentAt != parent.CreatedAt || l.CreatedByUserId != parent.AdministratorUserId
                    || l.Reason != parent.Reason || l.Source != "CanonicalInventory/v1" || l.OldBinCount == null
                    || l.NewBinCount != l.OldBinCount + l.ChangeAmount)) return error;
            var moves = await db.TreatmentLineageMovements.AsNoTracking().Where(m => m.OperationKey.StartsWith(parent.OperationKey + ":")).ToArrayAsync(ct);
            if (!result.Effects.SelectMany(e => e.MovementIds).Order().SequenceEqual(moves.Select(m => m.Id).Order())
                || moves.Any(m => m.ReceiptId != parent.ReceiptId || m.CreatedAt != parent.CreatedAt || m.OccurredAt != parent.CreatedAt
                    || m.MovementType != parent.ActionType || m.CreatedByUserId != parent.AdministratorUserId || m.BinCount <= 0)) return error;
            using var before = JsonDocument.Parse(parent.BeforeReceiptSnapshotJson);
            using var after = JsonDocument.Parse(parent.AfterReceiptSnapshotJson);
            var b = before.RootElement; var a = after.RootElement;
            string[] unchanged = ["id", "binCount", "cropYear", "growerLotId", "fruitProfileId", "growerNumber", "lotCode", "receiptType", "receivedAt", "warehouseId", "isDeleted"];
            if (unchanged.Any(f => b.GetProperty(f).ToString() != a.GetProperty(f).ToString())
                || b.GetProperty("id").GetInt64() != parent.ReceiptId || b.GetProperty("binCount").GetInt32() != parent.OldReceiptBinCount
                || b.GetProperty("concurrencyVersion").GetInt64() != change.ExpectedVersion
                || a.GetProperty("concurrencyVersion").GetInt64() != change.ExpectedVersion + 1
                || b.GetProperty("isDeleted").GetBoolean()
                || change.Mode != "Place" && b.GetProperty("roomId").GetInt32() != a.GetProperty("roomId").GetInt32()) return error;
            var action = change.Mode == "QuantityPosting" ? "CanonicalReceiptRoomReconciled" : "CanonicalReceiptFacilityCustody";
            var audits = await db.AuditLogs.AsNoTracking().Where(x => x.EntityName == "CanonicalInventory" && x.EntityKey == parent.Id.ToString()
                && x.Action == action).ToArrayAsync(ct);
            if (audits.Length != 1 || audits[0].UserId != parent.AdministratorUserId || audits[0].CreatedAt != parent.CreatedAt) return error;
            using var auditBefore = JsonDocument.Parse(audits[0].BeforeValuesJson!);
            using var auditAfter = JsonDocument.Parse(audits[0].AfterValuesJson!);
            if (auditBefore.RootElement.GetString() != parent.BeforeReceiptSnapshotJson
                || auditAfter.RootElement.GetProperty("afterReceiptSnapshotJson").GetString() != parent.AfterReceiptSnapshotJson) return error;
            if (change.Mode == "QuantityPosting")
            {
                var proof = await db.ReceiptRoomQuantityReconciliations.AsNoTracking().WithEvidence().SingleOrDefaultAsync(q => q.Id == parent.Id, ct);
                return proof != null && parent.ActionType == ReceiptRoomQuantityProof.Action && ReceiptRoomQuantityProof.Valid(proof)
                    && proof.Evidence == change.Evidence && !string.IsNullOrWhiteSpace(change.ReconciliationFingerprint)
                    && change.SourceRoomId == null && change.Destination == null && legs.Sum(l => l.ChangeAmount) == 0
                    && moves.Sum(m => m.BinCount) == -proof.AppliedAdjustment.ChangeAmount ? null : error;
            }
            var holds = await db.ReceiptFacilityCustodies.AsNoTracking().WithEvidence().Where(h => h.Override.ReceiptId == parent.ReceiptId).ToArrayAsync(ct);
            if (holds.Any(h => !ReceiptFacilityCustodyProof.Valid(h))) return error;
            if (change.Mode == "Hold")
                return parent.ActionType == ReceiptFacilityCustodyProof.Hold && change.Destination == null && change.SourceRoomId != null
                    && legs.All(l => l.ChangeAmount < 0 && l.RoomId == change.SourceRoomId)
                    && holds.Where(h => h.OverrideId == parent.Id).All(h => h.Evidence == change.Evidence)
                    && holds.Where(h => h.OverrideId == parent.Id).Select(h => h.InventoryAdjustmentId).Order().SequenceEqual(legs.Select(l => l.Id).Order())
                    && moves.Sum(m => m.BinCount) == -legs.Sum(l => l.ChangeAmount) ? null : error;
            return change.Mode == "Place" && parent.ActionType == ReceiptFacilityCustodyProof.Place && change.SourceRoomId == null && change.Destination != null
                && a.GetProperty("roomId").GetInt32() == change.Destination.RoomId
                && legs.All(l => l.ChangeAmount > 0 && l.RoomId == change.Destination.RoomId && l.WarehouseId == change.Destination.WarehouseId)
                && holds.SelectMany(h => h.Placements).Where(p => p.OverrideId == parent.Id).All(p => p.Evidence == change.Evidence)
                && holds.SelectMany(h => h.Placements).Where(p => p.OverrideId == parent.Id).Select(p => p.InventoryAdjustmentId).Order().SequenceEqual(legs.Select(l => l.Id).Order())
                && moves.Sum(m => m.BinCount) == legs.Sum(l => l.ChangeAmount) ? null : error;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException)
        { return error; }
    }
}
