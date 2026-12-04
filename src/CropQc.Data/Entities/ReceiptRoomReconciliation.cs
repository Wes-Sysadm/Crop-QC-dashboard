namespace CropQc.Data.Entities;

// These immutable relationships explain compensating ledger/custody effects.
// Quantities remain funded by the referenced ledger and movement, never by a
// second editable room balance.
public sealed class ReceiptRoomQuantityReconciliation
{
    public Guid Id { get; set; }
    public ReceiptInventoryOverride Override { get; set; } = null!;
    public long OriginalAdjustmentId { get; set; }
    public RoomInventoryAdjustment OriginalAdjustment { get; set; } = null!;
    public long CompensationAdjustmentId { get; set; }
    public RoomInventoryAdjustment CompensationAdjustment { get; set; } = null!;
    public long AppliedAdjustmentId { get; set; }
    public RoomInventoryAdjustment AppliedAdjustment { get; set; } = null!;
    public required string Evidence { get; set; }
}

public sealed class ReceiptFacilityCustody
{
    public long Id { get; set; }
    public Guid OverrideId { get; set; }
    public ReceiptInventoryOverride Override { get; set; } = null!;
    public long InventoryAdjustmentId { get; set; }
    public RoomInventoryAdjustment InventoryAdjustment { get; set; } = null!;
    public long MovementId { get; set; }
    public TreatmentLineageMovement Movement { get; set; } = null!;
    public required string Evidence { get; set; }
    public ICollection<ReceiptFacilityPlacement> Placements { get; } = new List<ReceiptFacilityPlacement>();
}

public sealed class ReceiptFacilityPlacement
{
    public long Id { get; set; }
    public long CustodyId { get; set; }
    public ReceiptFacilityCustody Custody { get; set; } = null!;
    public Guid OverrideId { get; set; }
    public ReceiptInventoryOverride Override { get; set; } = null!;
    public long InventoryAdjustmentId { get; set; }
    public RoomInventoryAdjustment InventoryAdjustment { get; set; } = null!;
    public long MovementId { get; set; }
    public TreatmentLineageMovement Movement { get; set; } = null!;
    public required string Evidence { get; set; }
}
