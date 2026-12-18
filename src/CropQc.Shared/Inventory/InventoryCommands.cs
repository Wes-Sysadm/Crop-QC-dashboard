using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace CropQc.Shared.Inventory;

public enum InventoryCommandKind
{
    RoomMove, WarehouseTransfer, Dump, ProcessorSale, OutsideWarehouseTransfer, InterCompanyDispatch,
    ReceiveTransfer, Loss, TreatmentAssignment, TreatmentReversal, ReceiptCorrection, Return,
    TransferEdit, ReopenTransfer, BaselineAdjustment, ReceiveStock, ReverseRoomMove, ReverseLoss, CancelRun, ReverseRunEntry, ReviseRun, ReturnTransitAllocation, ReceiptTreatmentAssignment,
    LegacyDump, ReceiptDepletion, ReverseDepletion, ReviseLegacyDump, ManualStockAddition, CorrectReceiptQuantity, VoidReceipt, UpdateReceiptMetadata, ImportBaseline, CorrectReceiptLocation, CorrectReceiptIdentity, ActivateReceiptInventory, CorrectOrasDefinition,
    AcknowledgeTransfer, PlaceReceiptCustody, ReverseReceiptAcknowledgment, ReverseReceiptPlacement,
    DirectTransfer, CorrectDirectTransfer, ConvertLegacyTransfer, ReconcileReceiptRoom
}
public enum InventoryCommandStatus { Committed, Replayed, InvalidIntent, Blocked, Stale, Conflict, RetryRequired }
public sealed record InventoryCommandSource(InventoryIdentity Identity, InventoryLocation Location,
    string ExpectedFingerprint, ImmutableArray<InventoryVersion> ExpectedVersions);
public sealed record InventoryCommandDestination(int WarehouseId, int RoomId);
public enum InventoryAdjustmentDirection { Decrease, Increase }
public sealed record InventoryCommandLine(InventoryCommandSource Source, int Quantity,
    string TreatmentSignature, InventoryCommandDestination? Destination = null, long? ReceiptId = null,
    InventoryAdjustmentDirection AdjustmentDirection = InventoryAdjustmentDirection.Decrease, decimal? PoundsPerBin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PackingSlice? Packing = null);
public sealed record InventoryCommand(string OperationKey, InventoryCommandKind Kind, int ActorId,
    DateTimeOffset EffectiveAt, string Reason, ImmutableArray<InventoryCommandLine> Lines,
    int? CounterpartyId = null, string? CustodyGroup = null, long? TreatmentApplicationId = null,
    int? TreatmentChemicalId = null, string? OriginalOperationKey = null,
    InventoryReceivingEvidence? ReceivingEvidence = null, InventoryProcessorTerms? ProcessorTerms = null,
    long? ExpectedTransferVersion = null, InventoryRunMetadata? Run = null, string? ApplicationIntent = null,
    InventoryDispatchMetadata? Dispatch = null, InventoryReceiptIntent? Receipt = null, long? PhysicalParentId = null, long? ExpectedParentVersion = null,
    long? DispatchMovementId = null, InventoryLegacyRunMetadata? LegacyRun = null, InventoryReceiptChange? ReceiptChange = null,
    InventoryReceiptMetadata? ReceiptMetadata = null, InventoryBaselineImport? Baseline = null, InventoryReceiptLocationChange? ReceiptLocation = null,
    InventoryReceiptIdentityChange? ReceiptIdentity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InventoryProductDefinitionChange? ProductDefinition = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InventoryReceiptCustodyIntent? ReceiptCustody = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InventoryLocationVerification? LocationVerification = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InventoryReceiptRoomReconciliation? RoomReconciliation = null);
public sealed record InventoryReceiptRoomReconciliation(long ReceiptId, long ExpectedVersion, string ExpectedFingerprint,
    string Mode, string Evidence, int? SourceRoomId = null, InventoryCommandDestination? Destination = null,
    string? ReconciliationFingerprint = null);
// An assignment is not a physical observation. Evidence is supplied by the operator,
// retained verbatim in the intent and audited together with the compensating movement.
public sealed record InventoryLocationVerification(bool PhysicallyVerified, string Evidence);
public sealed record InventoryReceiptCustodyIntent(long TransferId, long ReceiptId, long TransferVersion, long ReceiptVersion,
    ImmutableArray<InventoryCustodyQuantity> Allocations, InventoryCommandDestination? Destination = null);
// AcknowledgeTransfer uses dispatch movement IDs; PlaceReceiptCustody uses acknowledgement IDs.
public sealed record InventoryCustodyQuantity(long Id, int Quantity);
public sealed record InventoryProductDefinitionChange(int FruitProfileId, string ExpectedFingerprint);
public sealed record InventoryReceiptIdentityChange(long ReceiptId, long ExpectedVersion, string ExpectedFingerprint,
    InventoryReceiptIntent ExpectedReceipt, InventoryIdentity Target);
public sealed record InventoryReceiptLocationChange(long ReceiptId, long ExpectedVersion, string ExpectedFingerprint,
    InventoryReceiptIntent ExpectedReceipt, InventoryCommandDestination Destination,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SourceRoomId = null);
public sealed record InventoryBaselineImport(ImmutableArray<InventoryBaselineRow> Rows, string ExpectedFingerprint, bool ConfirmReplacement);
public sealed record InventoryBaselineRow(int CropYear, int WarehouseId, int RoomId, int GrowerLotId, int FruitProfileId,
    string Lot, string Variety, string Status, int Quantity, DateTimeOffset EffectiveAt, string Source, string Notes,
    string SourceRoomCode, string SourceSubLocation, string RoomDisplayName, int RoomSortOrder);
public sealed record InventoryReceiptMetadata(long ReceiptId, long ExpectedVersion, DateTimeOffset ReceivedAt, string ReceiptNumber,
    string GrowerName, InventoryReceiptIntent ExpectedReceipt, bool SameDayOnly = false);
public sealed record InventoryReceiptChange(long ReceiptId, long ExpectedVersion, string ExpectedFingerprint, int NewQuantity,
    ImmutableArray<InventoryReceiptQuantityAllocation> Allocations, string? VoidConfirmation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ConfirmAdditionalBinsUntreated = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] InventoryReceiptAdditionalStock? AdditionalStock = null);
public sealed record InventoryReceiptAdditionalStock(int RoomId, string ExpectedFingerprint, bool ConfirmPresent);
public sealed record InventoryReceiptQuantityAllocation(string Key, int Quantity);
public sealed record InventoryLegacyRunMetadata(int? FacilityWarehouseId, string? FacilityCode, string AssignmentSource);
public sealed record InventoryReceiptIntent(int CropYear, int WarehouseId, int RoomId, int GrowerLotId,
    int FruitProfileId, string ReceiptNumber, int Quantity, string ReceiptType = "Truck receipt");
public sealed record InventoryDispatchMetadata(string? Reference, string? Notes, bool? RequiresTruckReceipt = null);
public sealed record InventoryRunMetadata(int FacilityWarehouseId, int? SalesDeskId, string AssignmentSource, string? Notes);
public sealed record InventoryReceivingEvidence(long ReceiptId, long ExpectedVersion);
public sealed record InventoryProcessorTerms(decimal Rate, string Basis, string Currency, decimal? PoundsPerBin = null);
public sealed record InventoryCommandEffect(string PositionKey, int Before, int After, int Quantity,
    long? ParentId, ImmutableArray<long> LedgerIds, ImmutableArray<long> MovementIds);
public sealed record InventoryCommandResult(InventoryCommandStatus Status, string OperationKey, string Detail,
    ImmutableArray<InventoryCommandEffect> Effects, int Attempts = 1)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? OriginIssueCode { get; init; }
}
public interface IInventoryCommandExecutor
{
    Task<InventoryCommandResult> ExecuteAsync(InventoryCommand command, CancellationToken cancellationToken = default);
}

// Evidence requirements belong to the operation, never to a caller-supplied boolean.
public static class InventoryCommandPolicy
{
    public static InventoryOperationRequirements Requirements(InventoryCommandKind kind, InventoryCommandLine line) =>
        new(RequireKnownTreatment: kind != InventoryCommandKind.ManualStockAddition, RequireExactReceipt: kind is InventoryCommandKind.ReceiptCorrection or InventoryCommandKind.ReceiptTreatmentAssignment or InventoryCommandKind.ReceiptDepletion,
            ReceiptId: line.ReceiptId, TreatmentSignature: kind == InventoryCommandKind.ManualStockAddition ? null : line.TreatmentSignature,
            AllowedCustody: line.Source.Location.Custody, ExpectedFingerprint: line.Source.ExpectedFingerprint)
        { IncludePacking = kind == InventoryCommandKind.Dump || line.Packing != null, AllowIndependentCohorts = !IsTreatment(kind) || kind == InventoryCommandKind.ReceiptTreatmentAssignment };
    public static bool IsRoomMove(InventoryCommandKind kind) => kind is InventoryCommandKind.RoomMove
        or InventoryCommandKind.WarehouseTransfer or InventoryCommandKind.ReverseRoomMove
        or InventoryCommandKind.DirectTransfer or InventoryCommandKind.CorrectDirectTransfer;
    public static bool IsTreatment(InventoryCommandKind kind) => kind is InventoryCommandKind.TreatmentAssignment or InventoryCommandKind.TreatmentReversal or InventoryCommandKind.ReceiptTreatmentAssignment;
}

public sealed record InventoryProjectionChange(long Id, int BeforeQuantity, int AfterQuantity,
    long BeforeVersion, long AfterVersion, string BeforeDisposition, string AfterDisposition,
    string Signature, long? ReceiptId, ImmutableArray<long> ApplicationIds, string RawIdentityKey, string TreatmentState, DateTimeOffset BeforeUpdatedAt);
public sealed record InventoryNormalizationPlan(string Algorithm, string EvidenceVersion, string Fingerprint,
    string Reason, InventoryReceiptProvenance ReceiptProvenance, ImmutableArray<InventoryEvidenceReference> Evidence,
    ImmutableArray<InventoryProjectionChange> Changes, int ReplacementQuantity, long? ReplacementReceiptId, long? ReplacementProjectionId = null);

public static class InventoryNormalizationPlanner
{
    public const string Algorithm = "canonical-pool-supersession/v1";
    public static InventoryNormalizationPlan? Plan(InventoryPositionEvidence evidence, InventoryAvailabilityResult result)
    {
        if (!result.IsOperable || result.TreatmentConfidence != InventoryConfidence.Proven)
            throw new InvalidOperationException("Unproven availability cannot authorize projection writes.");
        var current = evidence.Projections.Where(x => x.Disposition == "Current").ToArray();
        // A depleted alias carries no allocation to normalize. Do not force a
        // proven mixed-treatment pool through untreated whole-pool replacement
        // solely to tidy its zero-bin historical identity spelling.
        if (current.Sum(x => x.Quantity) == result.AuthoritativeQuantity
            && current.Where(x => x.Quantity > 0).All(x => x.RawKey == result.Identity.Key)) return null;
        // An aggregate candidate is not a row allocation. Independently prove the entire
        // current pool WITHOUT ANY projection quantity, then supersede every identified
        // row. No surviving receipt allocation is invented or proportionally trimmed.
        var independent = InventoryAvailabilityResolver.Resolve(evidence with { Projections = [] }, new());
        if (!independent.IsOperable || independent.AvailableQuantity != result.AuthoritativeQuantity
            || independent.TreatmentSlices.Any(x => x.Signature != "u")
            || current.Any(x => !x.ExactIdentity || x.Quantity < 0 || x.Signature != "u" || !x.ApplicationIds.IsEmpty))
            throw new InvalidOperationException("No exact evidence-backed supersession plan exists.");
        return new(Algorithm, result.Proof.EvidenceVersion, result.Watermark.Fingerprint,
            "Retire exact old projection rows; recreate independently proven untreated pool without per-receipt allocation.",
            result.ReceiptProvenance, result.Proof.Evidence,
            // Depleted rows still occupy current-only identity/receipt keys. Include
            // them in the guarded supersession, retaining their links and zero
            // retired quantity instead of leaving a conflicting current alias.
            current.OrderBy(x => x.Id).Select(x => new InventoryProjectionChange(x.Id,
                x.Quantity, 0, x.Version, checked(x.Version + 1), "Current", "Historical", x.Signature, x.ReceiptId, x.ApplicationIds, x.RawKey, x.State, x.UpdatedAt)).ToImmutableArray(),
            result.AuthoritativeQuantity, result.ReceiptProvenance.Confidence == InventoryConfidence.Proven
                && result.ReceiptProvenance.ReceiptIds.Length == 1 ? result.ReceiptProvenance.ReceiptIds[0] : null);
    }
}
