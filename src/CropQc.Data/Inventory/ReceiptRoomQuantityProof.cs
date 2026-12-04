using CropQc.Data.Entities;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

public static class ReceiptRoomQuantityProof
{
    public const string Action = "RoomQuantityReconciliation";
    public static IQueryable<ReceiptRoomQuantityReconciliation> WithEvidence(this IQueryable<ReceiptRoomQuantityReconciliation> query) =>
        query.Include(x => x.Override).ThenInclude(x => x.InventoryAdjustments)
            .Include(x => x.OriginalAdjustment).ThenInclude(x => x.ReceiptInventoryOverride)
            .Include(x => x.OriginalAdjustment).ThenInclude(x => x.FruitProfile)
            .Include(x => x.CompensationAdjustment).Include(x => x.AppliedAdjustment);

    public static bool Valid(ReceiptRoomQuantityReconciliation record)
    {
        var original = record.OriginalAdjustment; var restored = record.CompensationAdjustment;
        var applied = record.AppliedAdjustment; var parent = record.Override;
        return !string.IsNullOrWhiteSpace(record.Evidence) && record.Evidence.Length <= 2000
            && parent.IsComplete && parent.ActionType == Action && parent.InventoryDelta == 0
            && parent.OldReceiptBinCount == parent.NewReceiptBinCount && parent.ExpectedAdjustmentCount == 2
            && parent.InventoryAdjustments.Count == 2 && parent.InventoryAdjustments.Any(x => x.Id == restored.Id)
            && parent.InventoryAdjustments.Any(x => x.Id == applied.Id)
            && original.AdjustmentType == "ReceiptAdminOverride" && original.ChangeAmount < 0
            && original.ReceiptInventoryOverride is { IsComplete: true, ActionType: ReceiptInventoryOverrideActionTypes.QuantityCorrection }
            && original.ReceiptInventoryOverride.InventoryDelta == original.ChangeAmount
            && original.ReceiptInventoryOverride.NewReceiptBinCount - original.ReceiptInventoryOverride.OldReceiptBinCount == original.ChangeAmount
            && original.ReceiptInventoryOverride.ReceiptId == parent.ReceiptId
            && original.Id != applied.Id && original.CreatedAt < parent.CreatedAt
            && restored.ChangeAmount == -original.ChangeAmount && applied.ChangeAmount == original.ChangeAmount
            && restored.RoomId == original.RoomId && applied.RoomId != original.RoomId
            && original.WarehouseId == applied.WarehouseId && original.WarehouseId == restored.WarehouseId
            && new[] { original, restored, applied }.All(x => x.ReceiptId == parent.ReceiptId
                && x.CropYear == original.CropYear && x.GrowerLotId == original.GrowerLotId
                && x.FruitProfileId == original.FruitProfileId && x.LotNumber == original.LotNumber
                && InventoryStatusIdentity.Normalize(x.InventoryStatus, original.FruitProfile?.ProductionType)
                    == InventoryStatusIdentity.Normalize(original.InventoryStatus, original.FruitProfile?.ProductionType))
            && new[] { restored, applied }.All(x => x.ReceiptInventoryOverrideId == parent.Id
                && x.AdjustmentType == Action && x.CreatedAt == parent.CreatedAt && x.AdjustmentAt == parent.CreatedAt
                && x.CreatedByUserId == parent.AdministratorUserId && x.InventoryInvariantVersion >= 2);
    }
}
