using CropQc.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

public static class ReceiptFacilityCustodyProof
{
    public const string Hold = "ReceiptFacilityHold";
    public const string Place = "ReceiptFacilityPlacement";
    public static IQueryable<ReceiptFacilityCustody> WithEvidence(this IQueryable<ReceiptFacilityCustody> query) =>
        query.Include(x => x.Override).ThenInclude(x => x.Receipt)
            .Include(x => x.InventoryAdjustment).Include(x => x.Movement).ThenInclude(x => x.SourceSegment).ThenInclude(x => x!.Applications)
            .Include(x => x.Placements).ThenInclude(x => x.Override)
            .Include(x => x.Placements).ThenInclude(x => x.InventoryAdjustment)
            .Include(x => x.Placements).ThenInclude(x => x.Movement);

    public static int Held(ReceiptFacilityCustody custody) => -custody.InventoryAdjustment.ChangeAmount
        - custody.Placements.Sum(p => p.InventoryAdjustment.ChangeAmount);

    public static bool Valid(ReceiptFacilityCustody custody)
    {
        var debit = custody.InventoryAdjustment; var move = custody.Movement; var parent = custody.Override;
        return parent.IsComplete && parent.ActionType == Hold && parent.InventoryDelta == 0
            && parent.OldReceiptBinCount == parent.NewReceiptBinCount && !string.IsNullOrWhiteSpace(custody.Evidence)
            && custody.Evidence.Length <= 2000 && parent.CurrentInventoryBefore == parent.CurrentInventoryAfter
            && debit.ReceiptInventoryOverrideId == parent.Id && debit.ReceiptId == parent.ReceiptId
            && debit.AdjustmentType == Hold && debit.ChangeAmount < 0 && debit.CreatedAt == parent.CreatedAt
            && debit.AdjustmentAt == parent.CreatedAt && debit.InventoryInvariantVersion >= 2
            && debit.CreatedByUserId == parent.AdministratorUserId && move.MovementType == Hold
            && move.ReceiptId == parent.ReceiptId && move.BinCount == -debit.ChangeAmount && move.CreatedAt == parent.CreatedAt
            && move.SourceRoomId == debit.RoomId && move.SourceSegment != null && move.DestinationRoomId == null
            && move.DestinationSegmentId == null && move.ReversesTreatmentLineageMovementId == null
            && Event(move, parent) && move.SourceSegment.ReceiptId == parent.ReceiptId
            && move.SourceSegment.RoomId == debit.RoomId && move.SourceSegment.WarehouseId == debit.WarehouseId
            && move.SourceSegment.CropYear == debit.CropYear && move.SourceSegment.GrowerLotId == debit.GrowerLotId
            && move.SourceSegment.FruitProfileId == debit.FruitProfileId && move.SourceSegment.LotNumberSnapshot == debit.LotNumber
            && move.IdentityKey == move.SourceSegment.IdentityKey && move.SourceSegment.CreatedAt <= parent.CreatedAt
            && Held(custody) >= 0 && custody.Placements.All(p =>
            {
                var credit = p.InventoryAdjustment; var arrival = p.Movement; var change = p.Override;
                return change.IsComplete && change.ActionType == Place && change.InventoryDelta == 0
                    && change.OldReceiptBinCount == change.NewReceiptBinCount && change.ReceiptId == parent.ReceiptId
                    && !string.IsNullOrWhiteSpace(p.Evidence) && change.CreatedAt > parent.CreatedAt
                    && p.Evidence.Length <= 2000 && change.CurrentInventoryBefore == change.CurrentInventoryAfter
                    && credit.ReceiptInventoryOverrideId == change.Id && credit.AdjustmentType == Place
                    && credit.ChangeAmount > 0 && credit.WarehouseId == debit.WarehouseId && credit.CreatedAt == change.CreatedAt
                    && credit.AdjustmentAt == change.CreatedAt && credit.CreatedByUserId == change.AdministratorUserId
                    && credit.InventoryInvariantVersion >= 2 && credit.CropYear == debit.CropYear
                    && credit.ReceiptId == parent.ReceiptId && arrival.ReceiptId == parent.ReceiptId
                    && arrival.MovementType == Place && arrival.SourceSegmentId == move.SourceSegmentId
                    && arrival.SourceRoomId == null && arrival.DestinationRoomId == credit.RoomId
                    && arrival.BinCount == credit.ChangeAmount && arrival.CreatedAt == change.CreatedAt
                    && arrival.DestinationSegmentId != null && arrival.ReversesTreatmentLineageMovementId == null
                    && Event(arrival, change);
            });
    }

    private static bool Event(TreatmentLineageMovement move, ReceiptInventoryOverride parent) =>
        move.OccurredAt == parent.CreatedAt && move.CreatedByUserId == parent.AdministratorUserId
        && move.OperationKey.StartsWith(parent.OperationKey + ":", StringComparison.Ordinal)
        && move.RoomTransferId == null && move.InterCrewTransferId == null && move.OutsideWarehouseTransferId == null
        && move.ProcessorShipmentLineId == null && move.BinsRunEntryId == null && move.RoomInventoryLossId == null
        && move.InventoryIdentityCorrectionId == null;
}
