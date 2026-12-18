using System.Text.Json;
using CropQc.Data.Entities;
using CropQc.Data.Exceptions;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

internal sealed record OriginFailure(string Code, string Detail, long? LedgerId = null, int? WarehouseId = null,
    long? ReceiptId = null, int? Arrival = null, int? Recorded = null)
{
    public IReadOnlyList<AffectedRecord> Records { get; init; } = [];
}

internal sealed class OriginEvidenceLimitException(string message) : InvalidOperationException(message);

/// <summary>Read-only validation of the single origin/custody chain before a
/// command consumes inventory. Neither projection counts nor treatment labels
/// can replace an authorized origin or the debit funding a custody credit.</summary>
internal static class InventoryOriginGuard
{
    internal static async Task<string?> ValidateAsync(CropQcDbContext db,
        IEnumerable<InventoryPositionEvidence> sources, DateTimeOffset asOf, CancellationToken ct, bool includeEmptyHistory = false)
        => (await InspectAsync(db, sources, asOf, ct, includeEmptyHistory)).Values.FirstOrDefault()?.Detail;

    internal static async Task<Dictionary<InventoryPositionEvidence, OriginFailure>> InspectAsync(CropQcDbContext db,
        IEnumerable<InventoryPositionEvidence> sources, DateTimeOffset asOf, CancellationToken ct, bool includeEmptyHistory = false)
    {
        var selected = sources.Where(x => x.AuthoritativeQuantity > 0 || includeEmptyHistory && !x.Ledger.IsDefaultOrEmpty)
            .Distinct().ToArray();
        var issues = new Dictionary<InventoryPositionEvidence, OriginFailure>();
        if (selected.Length > 0) await InspectRange(selected);
        return issues;

        // The normal path still loads one graph. On a limit, discard the incomplete
        // graph and retry smaller sets of roots against the same snapshot. Never
        // split a position's dependencies, reuse partial proof or reset a traversal.
        async Task InspectRange(InventoryPositionEvidence[] roots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var issue in await InspectBatchAsync(db, roots, asOf, ct))
                    issues.Add(issue.Key, issue.Value);
                return;
            }
            catch (OriginEvidenceLimitException limit)
            {
                if (roots.Length == 1)
                {
                    issues.Add(roots[0], new("OriginBound", limit.Message));
                    return;
                }
            }
            var middle = roots.Length / 2;
            await InspectRange(roots[..middle]);
            await InspectRange(roots[middle..]);
        }
    }

    private static async Task<Dictionary<InventoryPositionEvidence, OriginFailure>> InspectBatchAsync(
        CropQcDbContext db, InventoryPositionEvidence[] selected, DateTimeOffset asOf, CancellationToken ct)
    {
        var issues = new Dictionary<InventoryPositionEvidence, OriginFailure>();
        var initialIds = selected.SelectMany(x => x.Ledger).Select(x => x.Id).Distinct().ToArray();
        var all = (await Read(db.RoomInventoryAdjustments.AsNoTracking().Where(x => initialIds.Contains(x.Id)), ct)).ToDictionary(x => x.Id);
        var legacyReconciliations = await Read(db.InventoryIdentityCorrections.AsNoTracking().Where(x => x.IsActive && x.IsComplete
            && x.SourceGrowerLotId == null && x.CorrectedReceiptId == null && x.CreatedAt <= asOf), ct);
        var legacyScopes = legacyReconciliations.Select(x => (Change: x, Scope: LegacyGrowerReconciliationOrigin.Scope(x)))
            .Where(x => x.Scope != null).ToArray();
        for (var depth = 0; ; depth++)
        {
            if (depth == 32) throw new OriginEvidenceLimitException("Inventory origin chain exceeds the supported 32-step evidence bound.");
            var growers = all.Values.Select(x => x.GrowerLotId ?? -1).Where(x => x != -1).Distinct().ToArray();
            var receipts = all.Values.Select(x => x.ReceiptId ?? -1).Where(x => x != -1).Distinct().ToArray();
            var transfers = all.Values.Select(x => x.RoomTransferId ?? -1).Where(x => x != -1).Distinct().ToArray();
            var crews = all.Values.Select(x => x.InterCrewTransferId ?? -1).Where(x => x != -1).Distinct().ToArray();
            var outsides = all.Values.Select(x => x.OutsideWarehouseTransferId ?? -1).Where(x => x != -1).Distinct().ToArray();
            var processors = all.Values.Select(x => x.ProcessorShipmentLineId ?? -1).Where(x => x != -1).Distinct().ToArray();
            var runs = all.Values.Select(x => x.ActualRunId ?? -1).Where(x => x != -1).Distinct().ToArray();
            var losses = all.Values.Select(x => x.RoomInventoryLossId ?? -1).Where(x => x != -1).Distinct().ToArray();
            var depletions = all.Values.Select(x => x.RoomDepletionId ?? -1).Where(x => x != -1).Distinct().ToArray();
            var overrides = all.Values.Select(x => x.ReceiptInventoryOverrideId ?? Guid.Empty).Where(x => x != Guid.Empty).Distinct().ToArray();
            var identities = all.Values.Select(x => x.InventoryIdentityCorrectionId ?? Guid.Empty).Where(x => x != Guid.Empty).Distinct().ToArray();
            var missingPositions = legacyScopes.Where(x => growers.Contains(x.Change.TargetGrowerLotId)).Select(x => x.Scope!)
                .Concat(all.Values.Where(x => x.GrowerLotId == null && x.CropYear != null && x.FruitProfileId != null)
                    .Select(x => new LegacyGrowerReconciliationOrigin(x.WarehouseId, x.RoomId, x.CropYear!.Value, x.FruitProfileId!.Value, x.LotNumber, 0))).ToArray();
            var legacyRooms = missingPositions.Select(x => x.RoomId).Distinct().ToArray();
            var legacyCrops = missingPositions.Select(x => x.CropYear).Distinct().ToArray();
            var legacyProfiles = missingPositions.Select(x => x.FruitProfileId).Distinct().ToArray();
            var legacyLots = missingPositions.Select(x => x.Lot?.Trim().ToUpperInvariant() ?? "").Distinct().ToArray();
            var expanded = await Read(db.RoomInventoryAdjustments.AsNoTracking().Where(x => x.CreatedAt <= asOf &&
                (growers.Contains(x.GrowerLotId ?? -1) || receipts.Contains(x.ReceiptId ?? -1)
                || transfers.Contains(x.RoomTransferId ?? -1) || crews.Contains(x.InterCrewTransferId ?? -1)
                || outsides.Contains(x.OutsideWarehouseTransferId ?? -1) || processors.Contains(x.ProcessorShipmentLineId ?? -1)
                || runs.Contains(x.ActualRunId ?? -1) || losses.Contains(x.RoomInventoryLossId ?? -1)
                || depletions.Contains(x.RoomDepletionId ?? -1) || overrides.Contains(x.ReceiptInventoryOverrideId ?? Guid.Empty)
                || identities.Contains(x.InventoryIdentityCorrectionId ?? Guid.Empty)
                || x.GrowerLotId == null && legacyRooms.Contains(x.RoomId) && legacyCrops.Contains(x.CropYear ?? -1)
                    && legacyProfiles.Contains(x.FruitProfileId ?? -1) && legacyLots.Contains(x.LotNumber.Trim().ToUpper()))), ct);
            var changed = false;
            foreach (var row in expanded) changed |= all.TryAdd(row.Id, row);
            if (all.Count > InventoryEvidenceLoader.MaximumEvidenceRowsPerTable) throw new OriginEvidenceLimitException("Inventory origin evidence exceeds the safe row bound.");
            if (!changed) break;
        }
        var receiptIds = all.Values.Where(x => x.ReceiptId != null).Select(x => x.ReceiptId!.Value)
            .Concat(selected.SelectMany(x => x.Receipts).Select(x => x.Id)).Distinct().ToArray();
        var reconciliationLedgerIds = all.Keys.ToArray();
        var roomReconciliations = all.Values.Any(r => r.AdjustmentType == ReceiptRoomQuantityProof.Action)
            ? await Read(db.ReceiptRoomQuantityReconciliations.AsNoTracking().WithEvidence()
                .Where(r => reconciliationLedgerIds.Contains(r.OriginalAdjustmentId) && r.Override.CreatedAt <= asOf), ct) : [];
        var compensatedDebits = roomReconciliations.Where(ReceiptRoomQuantityProof.Valid)
            .ToDictionary(r => r.OriginalAdjustmentId, r => r.AppliedAdjustment);
        var recordedReceipts = (await Read(db.Receipts.AsNoTracking().Where(x => receiptIds.Contains(x.Id)), ct)).ToDictionary(x => x.Id);
        var facilityCustody = all.Values.Any(r => r.AdjustmentType == ReceiptFacilityCustodyProof.Place)
            ? await Read(db.ReceiptFacilityCustodies.AsNoTracking().WithEvidence()
                .Where(h => receiptIds.Contains(h.Override.ReceiptId)), ct) : [];
        var revisions = await Read(db.ReceiptInventoryOverrides.AsNoTracking().Where(x => receiptIds.Contains(x.ReceiptId)), ct);
        var legacyKeys = revisions.Where(x => x.ActionType == ReceiptInventoryOverrideActionTypes.InventoryReclassification)
            .Select(x => x.Id.ToString()).ToArray();
        var legacyAudits = legacyKeys.Length == 0 ? [] : await Read(db.AuditLogs.AsNoTracking()
            .Where(x => x.EntityName == nameof(ReceiptInventoryOverride) && legacyKeys.Contains(x.EntityKey)), ct);
        var editedReceiptKeys = all.Values.Where(x => x.AdjustmentType == "ReceiptEdit" && x.ReceiptId != null)
            .Select(x => x.ReceiptId!.Value.ToString()).Distinct().ToArray();
        var receiptAudits = editedReceiptKeys.Length == 0 ? [] : await Read(db.AuditLogs.AsNoTracking()
            .Where(x => x.EntityName == nameof(Receipt) && editedReceiptKeys.Contains(x.EntityKey)), ct);
        var ledgerIds = all.Keys.ToArray();
        var runEntries = await Read(db.BinsRunEntries.AsNoTracking().Where(x => ledgerIds.Contains(x.InventoryAdjustmentId)), ct);
        var identityMap = await CanonicalIdentityMap.LoadAsync(db, receiptIds, ct);
        var correctionReceiptIds = identityMap.Corrections.Where(x => x.CorrectedReceiptId != null).Select(x => x.CorrectedReceiptId!.Value).Distinct().ToArray();
        var mappedMovements = correctionReceiptIds.Length == 0 ? [] : await Read(db.TreatmentLineageMovements.AsNoTracking()
            .Where(x => correctionReceiptIds.Contains(x.ReceiptId ?? -1)), ct);
        var operationKeys = all.Values.Where(x => x.ChangeAmount > 0 && x.AdjustmentType is "ManualTrueUp" or "StartingInventoryImport")
            .SelectMany(x => Prefixes(x.InventoryOperationKey)).Distinct().ToArray();
        var commands = await Read(db.InventoryCommands.AsNoTracking().Where(x => operationKeys.Contains(x.OperationKey)), ct);
        var reconciliationKeys = legacyReconciliations.Select(x => x.Id.ToString()).ToArray();
        var reconciliationAudits = reconciliationKeys.Length == 0 ? [] : await Read(db.AuditLogs.AsNoTracking()
            .Where(x => x.EntityName == nameof(InventoryIdentityCorrection) && reconciliationKeys.Contains(x.EntityKey)), ct);
        var reconciliationIds = legacyReconciliations.Select(x => x.Id).ToArray();
        var reconciliationMovementParents = reconciliationIds.Length == 0 ? [] : await Read(db.TreatmentLineageMovements.AsNoTracking()
            .Where(x => reconciliationIds.Contains(x.InventoryIdentityCorrectionId ?? Guid.Empty)).Select(x => x.InventoryIdentityCorrectionId).Distinct(), ct);
        var reconciledPools = legacyScopes.Where(x => legacyScopes.Count(y => y.Scope!.WarehouseId == x.Scope!.WarehouseId
                && y.Scope.RoomId == x.Scope.RoomId && y.Scope.CropYear == x.Scope.CropYear
                && y.Scope.FruitProfileId == x.Scope.FruitProfileId
                && string.Equals(y.Scope.Lot?.Trim(), x.Scope.Lot?.Trim(), StringComparison.OrdinalIgnoreCase)) == 1
            && !reconciliationMovementParents.Contains(x.Change.Id)
            && x.Scope!.IsProven(x.Change, all.Values.ToArray(), reconciliationAudits.Where(a => a.EntityKey == x.Change.Id.ToString()).ToArray(), asOf))
            .Select(x => x.Scope!).ToArray();
        var editLots = all.Values.Where(x => x.AdjustmentType == "ReceiptEdit").Select(x => x.GrowerLotId).ToHashSet();
        var transferIds = all.Values.Where(x => editLots.Contains(x.GrowerLotId) && x.RoomTransferId != null)
            .Select(x => x.RoomTransferId!.Value).Distinct().ToArray();
        var parents = transferIds.Length == 0 ? [] : await Read(db.RoomTransfers.AsNoTracking().Where(x => transferIds.Contains(x.Id)
            || transferIds.Contains(x.ReversesRoomTransferId ?? -1) || transferIds.Contains(x.CorrectsRoomTransferId ?? -1)), ct);
        var movements = transferIds.Length == 0 ? [] : await Read(db.TreatmentLineageMovements.AsNoTracking()
            .Where(x => transferIds.Contains(x.RoomTransferId ?? -1)).Select(x => x.RoomTransferId).Distinct(), ct);
        var byRoom = all.Values.ToLookup(x => (x.WarehouseId, x.RoomId));
        var byReceipt = all.Values.ToLookup(x => x.ReceiptId);
        var byParent = all.Values.ToLookup(Parent);
        var memo = new Dictionary<long, OriginFailure?>();
        var visiting = new HashSet<long>();
        OriginFailure? failure = null;
        foreach (var position in selected)
        {
            ct.ThrowIfCancellationRequested();
            failure = null;
            if (position.Ledger.IsDefaultOrEmpty || position.Ledger.Any(l => !all.ContainsKey(l.Id)))
                failure = new("OriginMissing", "No complete origin/custody ledger supports the selected inventory.");
            else
                foreach (var row in position.Ledger.Select(l => all[l.Id]).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id))
                    if (!Validate(row)) break;
            if (failure != null) issues[position] = failure;
        }
        return issues;

        bool Validate(RoomInventoryAdjustment row)
        {
            if (memo.TryGetValue(row.Id, out var known))
            {
                failure ??= known;
                return known == null;
            }
            if (!visiting.Add(row.Id)) return Fail(row, "custody cycle has no earlier authorized origin", "CustodyCycle");
            var valid = row.ChangeAmount == 0 || (row.ChangeAmount < 0 ? Debit(row) : Credit(row));
            visiting.Remove(row.Id);
            if (!valid)
            {
                failure ??= new("OriginIncomplete", $"Ledger {row.Id}: the recorded origin/custody chain is incomplete.", row.Id, row.WarehouseId);
                var links = new List<AffectedRecord>(failure.Records)
                {
                    new("Ledger", row.Id.ToString(), row.WarehouseId),
                    new("Room", row.RoomId.ToString(), row.WarehouseId)
                };
                if (row.ReceiptId is long receipt && recordedReceipts.TryGetValue(receipt, out var source))
                    links.Add(new("Receipt", receipt.ToString(), source.WarehouseId));
                if (failure.Code == "ReceiptRevisionUnverified" && failure.LedgerId == row.Id)
                {
                    foreach (var edit in byReceipt[row.ReceiptId].Where(l => l.AdjustmentType == "ReceiptEdit"))
                        links.Add(new("Ledger", edit.Id.ToString(), edit.WarehouseId));
                    foreach (var audit in receiptAudits.Where(a => a.EntityKey == row.ReceiptId.ToString()))
                        links.Add(new("Audit", audit.Id.ToString(), row.WarehouseId));
                }
                if (row.RoomTransferId is long transfer)
                    links.Add(new("RoomTransfer", transfer.ToString(), null));
                if (row.ActualRunId is long run) links.Add(new("ActualRun", run.ToString(), row.WarehouseId));
                failure = failure with { Records = links };
            }
            memo[row.Id] = valid ? null : failure;
            return valid;
        }

        bool Debit(RoomInventoryAdjustment row)
        {
            if (compensatedDebits.TryGetValue(row.Id, out var applied)) return Validate(applied);
            // A proven reconciliation settles its original source account, whose
            // separate balance was checked against the recorded ledger/snapshot.
            // Physical withdrawals still use the reconciled shared pool.
            var reconcilesSourceAccount = reconciledPools.Any(pool => pool.CorrectionId == row.InventoryIdentityCorrectionId);
            var prior = byRoom[(row.WarehouseId, row.RoomId)].Where(x => SamePosition(x, row) && Earlier(x, row)
                && (!reconcilesSourceAccount || SameIdentity(x, row))).ToArray();
            if (prior.Sum(x => (long)x.ChangeAmount) < -(long)row.ChangeAmount)
                return Fail(row, "withdrawal exceeds custody established by earlier committed events", "UnfundedWithdrawal");
            return prior.Where(x => x.ChangeAmount > 0).All(Validate);
        }

        bool Credit(RoomInventoryAdjustment row)
        {
            if (row.AdjustmentType == ReceiptFacilityCustodyProof.Place)
            {
                var held = facilityCustody.SingleOrDefault(h => h.Placements.Any(p => p.InventoryAdjustmentId == row.Id));
                if (held == null || !ReceiptFacilityCustodyProof.Valid(held) || held.Movement.SourceSegment == null)
                    return Fail(row, "placement lacks its funded facility-held allocation", "MissingFacilityAllocation");
                var current = identityMap.Resolve(InventoryEvidenceLoader.SegmentIdentity(held.Movement.SourceSegment), held.Override.ReceiptId).Current;
                var placed = identityMap.Resolve(new(row.CropYear, row.GrowerLotId, row.FruitProfileId,
                    row.LotNumber, row.LotNumber, "", "", null, ""), held.Override.ReceiptId).Current;
                return current.CropYear == placed.CropYear && current.GrowerLotId == placed.GrowerLotId && current.FruitProfileId == placed.FruitProfileId
                    && current.Lot == placed.Lot && Validate(held.InventoryAdjustment)
                    || Fail(row, "placement identity does not follow its held receipt origin", "PlacementIdentityMismatch");
            }
            if (row.AdjustmentType == "ReceiptAdd")
            {
                if (row.ReceiptId is not long id || !recordedReceipts.TryGetValue(id, out var receipt) || receipt.IsTransferReceipt)
                    return Fail(row, "missing ordinary receipt origin; transfer evidence cannot originate inventory", "MissingReceiptOrigin");
                if (byReceipt[id].Count(x => x.AdjustmentType == "ReceiptAdd") != 1)
                    return Fail(row, $"receipt {id} has duplicate inventory origins", "DuplicateOrigin");
                var first = revisions.Where(x => x.ReceiptId == id).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefault();
                if (first == null)
                    return InitialIncrease(receipt) || row.CropYear == receipt.CropYear && row.GrowerLotId == receipt.GrowerLotId
                        && row.FruitProfileId == receipt.FruitProfileId && row.LotNumber == receipt.LotCode
                        && row.ChangeAmount == receipt.BinCount || Fail(row, $"receipt {id} differs from its origin without a proven revision", "ReceiptRevisionUnverified", receipt.BinCount);
                try
                {
                    using var before = JsonDocument.Parse(first.BeforeReceiptSnapshotJson);
                    var original = before.RootElement;
                    // The original typed ReceiptCorrection command recorded a
                    // scalar bin count. The committed revision proves quantity;
                    // unchanged receipt identity still proves the origin.
                    if (original.ValueKind == JsonValueKind.Number)
                    {
                        var mapped = identityMap.Resolve(new(row.CropYear, row.GrowerLotId, row.FruitProfileId,
                            row.LotNumber, row.LotNumber, "", "", null, ""), id).Current;
                        return first.IsComplete && first.ActionType == ReceiptInventoryOverrideActionTypes.QuantityCorrection
                            && original.TryGetInt32(out var oldBins) && oldBins == first.OldReceiptBinCount && oldBins == row.ChangeAmount
                            && mapped.CropYear == receipt.CropYear && mapped.GrowerLotId == receipt.GrowerLotId
                            && mapped.FruitProfileId == receipt.FruitProfileId && mapped.Lot == receipt.LotCode
                            || Fail(row, $"receipt {id}'s scalar correction does not prove its original quantity and identity", "CorrectionOriginMismatch");
                    }
                    return first.IsComplete && original.GetProperty("id").GetInt64() == id
                        && original.GetProperty("binCount").GetInt32() == row.ChangeAmount
                        && original.GetProperty("cropYear").GetInt32() == row.CropYear
                        && (original.GetProperty("growerLotId").ValueKind == JsonValueKind.Null
                            ? row.GrowerLotId == null : original.GetProperty("growerLotId").GetInt32() == row.GrowerLotId)
                        && original.GetProperty("fruitProfileId").GetInt32() == row.FruitProfileId
                        || Fail(row, $"receipt {id}'s original revision snapshot does not match its arrival", "RevisionSnapshotMismatch");
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
                { return Fail(row, $"receipt {id}'s original revision snapshot is missing or malformed", "RevisionSnapshotInvalid"); }
            }
            if (row.AdjustmentType == "ReceiptEdit")
                return row.ReceiptId is long editedId && recordedReceipts.TryGetValue(editedId, out var editedReceipt)
                    && InitialIncrease(editedReceipt)
                    || Fail(row, "legacy receipt increase lacks a unique original arrival and matching initial-edit audit", "InitialIncreaseUnverified");
            if (row.ReceiptInventoryOverrideId is Guid changeId)
            {
                var change = revisions.SingleOrDefault(x => x.Id == changeId);
                // Before identity maps existed, Admin reclassification retained
                // its authorization in the override, snapshots and atomic audit.
                // A raw-identity filter would discard its legitimate debit.
                if (change?.ActionType == ReceiptInventoryOverrideActionTypes.InventoryReclassification
                    && row.InventoryIdentityCorrectionId == null && row.InventoryInvariantVersion == 1
                    && all.Values.Any(x => x.ReceiptInventoryOverrideId == changeId && x.ChangeAmount < 0 && !SameIdentity(x, row)))
                {
                    var legs = all.Values.Where(x => x.ReceiptInventoryOverrideId == changeId).OrderBy(x => x.Id).ToArray();
                    var origins = all.Values.Where(x => x.ReceiptId == change.ReceiptId && x.AdjustmentType == "ReceiptAdd").ToArray();
                    return LegacyReceiptReclassificationOrigin.IsProven(change, legs,
                            legacyAudits.Where(x => x.EntityKey == changeId.ToString()).ToArray(), asOf)
                        && origins.Length == 1 && Earlier(origins[0], legs[0]) && SamePosition(origins[0], legs[0])
                        && origins[0].ChangeAmount == change.OldReceiptBinCount && Validate(origins[0])
                        // This bounded legacy shape reclassified the full arrival
                        // before any intervening withdrawal could obscure ownership.
                        && !all.Values.Any(x => x.ChangeAmount < 0 && SamePosition(x, legs[0])
                            && Earlier(origins[0], x) && Earlier(x, legs[0]))
                        && legs.Where(x => x.ChangeAmount < 0).All(Validate)
                        || Fail(row, "legacy receipt reclassification lacks consistent parent, snapshot, ledger, audit or prior-origin evidence", "ReclassificationUnverified");
                }
                if (change is { IsComplete: true, InventoryDelta: > 0 }
                    && change.ActionType == ReceiptInventoryOverrideActionTypes.QuantityCorrection
                    && all.Values.Where(x => x.ReceiptInventoryOverrideId == changeId).Sum(x => x.ChangeAmount) == change.InventoryDelta)
                {
                    var origins = all.Values.Where(x => x.ReceiptId == change.ReceiptId && x.AdjustmentType == "ReceiptAdd").ToArray();
                    return origins.Length == 1 && Validate(origins[0]) || Fail(row, "receipt increase lacks one original authorized receipt", "IncreaseOriginMissing");
                }
            }
            if (row.AdjustmentType is "ManualTrueUp" or "StartingInventoryImport")
            {
                foreach (var command in commands.Where(x => row.InventoryOperationKey?.StartsWith(x.OperationKey + ":", StringComparison.Ordinal) == true))
                {
                    var intent = JsonSerializer.Deserialize<InventoryCommand>(command.IntentJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    var result = JsonSerializer.Deserialize<InventoryCommandResult>(command.ResultJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    if (intent?.Kind is InventoryCommandKind.ManualStockAddition or InventoryCommandKind.BaselineAdjustment or InventoryCommandKind.ImportBaseline
                        && result?.Effects.Any(x => x.LedgerIds.Contains(row.Id)) == true) return true;
                }
                return Fail(row, "opening/addition entry lacks its authorized origin command", "AdditionCommandMissing");
            }
            var parent = Parent(row);
            if (row.AdjustmentType == "BinsRunReversal")
            {
                var reversal = runEntries.SingleOrDefault(x => x.InventoryAdjustmentId == row.Id);
                var original = reversal?.ReversesBinsRunEntryId is long entryId ? runEntries.SingleOrDefault(x => x.Id == entryId) : null;
                if (original == null || !all.TryGetValue(original.InventoryAdjustmentId, out var debit)
                    || row.ChangeAmount > -debit.ChangeAmount
                    || runEntries.Where(x => x.ReversesBinsRunEntryId == original.Id).Sum(x => x.BinsRun) != -debit.ChangeAmount)
                    return Fail(row, "packing restoration lacks its unique original consumption entry", "RestorationUnverified");
                return Validate(debit);
            }
            if (parent == null) return Fail(row, $"{row.AdjustmentType} credit lacks a recorded origin or custody parent", "OriginParentMissing");
            var historicalParent = byParent[parent].Where(x => Earlier(x, row) || x.CreatedAt == row.CreatedAt).ToArray();
            var correctedAllocation = mappedMovements.Where(m => MovementParent(m) == parent && m.DestinationRoomId == row.RoomId
                && m.CreatedAt == row.CreatedAt && m.ReceiptId != null).ToArray();
            var followsCorrection = correctedAllocation.Length > 0 && correctedAllocation.Sum(x => x.BinCount) == row.ChangeAmount
                && correctedAllocation.All(m =>
                {
                    var fields = m.IdentityKey.Split('|');
                    if (fields.Length != 9 || !int.TryParse(fields[0], out var crop) || !int.TryParse(fields[1], out var grower)
                        || !int.TryParse(fields[2], out var profile)) return false;
                    var current = identityMap.Resolve(new(crop, grower, profile, fields[4], fields[3], fields[5], fields[6],
                        bool.TryParse(fields[7], out var organic) ? organic : null, fields[8]), m.ReceiptId).Current;
                    return current.CropYear == row.CropYear && current.GrowerLotId == row.GrowerLotId && current.FruitProfileId == row.FruitProfileId
                        && identityMap.Corrections.Any(c => c.CorrectedReceiptId == m.ReceiptId
                            && historicalParent.Any(debit => debit.ChangeAmount < 0 && c.SourceCropYear == debit.CropYear
                                && c.SourceGrowerLotId == debit.GrowerLotId && c.SourceFruitProfileId == debit.FruitProfileId));
                });
            var siblings = historicalParent.Where(x => row.InventoryIdentityCorrectionId != null || followsCorrection || SameIdentity(x, row)).ToArray();
            var debits = siblings.Where(x => x.ChangeAmount < 0).ToArray();
            if (debits.Length == 0 || siblings.Sum(x => (long)x.ChangeAmount) > 0)
                return Fail(row, $"custody parent {parent} credits more inventory than its recorded debits", "CustodyImbalance");
            return debits.All(Validate);
        }

        bool Fail(RoomInventoryAdjustment row, string detail, string code, int? recorded = null)
        {
            failure ??= new(code, $"Ledger {row.Id}: {detail}.", row.Id, row.WarehouseId, row.ReceiptId, row.ChangeAmount, recorded);
            return false;
        }

        bool InitialIncrease(Receipt receipt)
        {
            if (revisions.Any(x => x.ReceiptId == receipt.Id)) return false;
            var origins = byReceipt[receipt.Id].Where(x => x.AdjustmentType == "ReceiptAdd").ToArray();
            var edits = byReceipt[receipt.Id].Where(x => x.AdjustmentType == "ReceiptEdit").ToArray();
            if (origins.Length != 1 || edits.Length != 1) return false;
            var audits = receiptAudits.Where(x => x.EntityKey == receipt.Id.ToString()).ToArray();
            var origin = origins[0];
            if (!LegacyInitialReceiptIncrease.IsProven(receipt, origin, edits[0], audits, asOf)) return false;
            var history = byRoom[(origin.WarehouseId, origin.RoomId)].Where(x => SamePosition(x, origin)
                && x.CreatedAt <= audits[0].CreatedAt).ToArray();
            var withdrawals = history.Where(x => x.ChangeAmount < 0 && Earlier(origin, x)).ToArray();
            if (withdrawals.Length == 0) return true;
            // Recognize only a single balanced, independently funded legacy transfer.
            // Never let a later increase fund an earlier withdrawal or assign receipt ancestry.
            if (withdrawals.Length != 1 || withdrawals[0].RoomTransferId is not long id || movements.Contains(id)) return false;
            var legs = all.Values.Where(x => x.RoomTransferId == id).ToArray();
            var transfer = parents.SingleOrDefault(t => t.Id == id);
            if (transfer == null || parents.Any(t => t.CorrectsRoomTransferId == id || t.ReversesRoomTransferId == id)
                || !LegacyInitialReceiptIncrease.IndependentTransfer(origin, edits[0], withdrawals[0], legs, transfer)) return false;
            var funding = history.Where(x => x.Id != origin.Id && Earlier(x, withdrawals[0])).ToArray();
            return funding.All(x => SameIdentity(x, origin) && x.AdjustmentType == "ReceiptAdd" && x.ChangeAmount > 0
                    && x.ReceiptId is long other && other != receipt.Id && x.AdjustmentAt <= transfer.TransferredAt
                    && recordedReceipts.TryGetValue(other, out var arrival) && !arrival.IsDeleted
                    && arrival.RoomId == x.RoomId && arrival.WarehouseId == x.WarehouseId && arrival.BinCount == x.ChangeAmount
                    && byReceipt[other].Count(l => l.AdjustmentType == "ReceiptAdd") == 1
                    && !revisions.Any(r => r.ReceiptId == other) && Validate(x))
                && funding.Sum(x => (long)x.ChangeAmount) + origin.ChangeAmount == withdrawals[0].OldBinCount
                && funding.Sum(x => (long)x.ChangeAmount) >= transfer.BinCount
                && funding.Any(x => x.ReceiptId == withdrawals[0].ReceiptId);
        }

        bool SamePosition(RoomInventoryAdjustment a, RoomInventoryAdjustment b) =>
            a.WarehouseId == b.WarehouseId && a.RoomId == b.RoomId
            && (SameIdentity(a, b) || reconciledPools.Any(pool => pool.Authorizes(a) && pool.Authorizes(b)));

        string? MovementParent(TreatmentLineageMovement move) => move.RoomTransferId is long room ? $"room:{room}"
            : move.InterCrewTransferId is long crew ? $"crew:{crew}" : move.OutsideWarehouseTransferId is long outside ? $"outside:{outside}"
            : move.ProcessorShipmentLineId is long processor ? $"processor:{processor}" : move.RoomInventoryLossId is long loss ? $"loss:{loss}"
            : move.InventoryIdentityCorrectionId is Guid identity ? $"identity:{identity}"
            : move.BinsRunEntryId is long entry && runEntries.SingleOrDefault(x => x.Id == entry) is { } runEntry
                && all.TryGetValue(runEntry.InventoryAdjustmentId, out var adjustment) ? Parent(adjustment) : null;
    }

    private static bool Earlier(RoomInventoryAdjustment a, RoomInventoryAdjustment b) =>
        a.CreatedAt < b.CreatedAt || a.CreatedAt == b.CreatedAt && a.Id < b.Id;
    private static bool SameIdentity(RoomInventoryAdjustment a, RoomInventoryAdjustment b) =>
        a.CropYear == b.CropYear && a.GrowerLotId == b.GrowerLotId && a.FruitProfileId == b.FruitProfileId
        && string.Equals(a.LotNumber.Trim(), b.LotNumber.Trim(), StringComparison.OrdinalIgnoreCase);
    private static string? Parent(RoomInventoryAdjustment row) => row.RoomTransferId is long room ? $"room:{room}"
        : row.InterCrewTransferId is long crew ? $"crew:{crew}" : row.OutsideWarehouseTransferId is long outside ? $"outside:{outside}"
        : row.ProcessorShipmentLineId is long processor ? $"processor:{processor}" : row.RoomInventoryLossId is long loss ? $"loss:{loss}"
        : row.InventoryIdentityCorrectionId is Guid identity ? $"identity:{identity}" : row.ReceiptInventoryOverrideId is Guid change ? $"receipt-change:{change}"
        : row.RoomDepletionId is long depletion ? $"depletion:{depletion}" : row.ActualRunId is long run ? $"run:{run}" : null;
    private static IEnumerable<string> Prefixes(string? key)
    {
        if (key == null) yield break;
        for (var index = key.IndexOf(':'); index >= 0; index = key.IndexOf(':', index + 1)) yield return key[..index];
    }
    private static async Task<List<T>> Read<T>(IQueryable<T> query, CancellationToken ct)
    {
        var rows = await query.Take(InventoryEvidenceLoader.MaximumEvidenceRowsPerTable + 1).ToListAsync(ct);
        if (rows.Count > InventoryEvidenceLoader.MaximumEvidenceRowsPerTable) throw new OriginEvidenceLimitException("Origin evidence exceeds the safe row bound.");
        return rows;
    }
}
