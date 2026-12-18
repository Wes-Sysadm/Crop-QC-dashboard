using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using CropQc.Data.Entities;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data.Inventory;

public sealed partial class InventoryCommandExecutor
{
    private sealed record Rebooking(ActualRun Run, ActualRunRevision Previous, InventoryCommand Revision,
        BinsRunEntry[] Entries, Dictionary<long, PackingSlice> Original);

    // Restore linked accounting in reverse order inside the caller's Serializable transaction.
    // No cancellation, independent commit, redating or new inventory origin.
    private async Task<List<Rebooking>> PrepareChronologyAsync(CropQcDbContext db, CanonicalProjectionFactory factory,
        InventoryCommand command, DateTimeOffset now, int attempt, CancellationToken ct,
        IReadOnlyDictionary<string, InventoryRunCorrectionPosition>? corrections = null)
    {
        var plans = new List<Rebooking>();
        if (command.Kind != InventoryCommandKind.Dump || !command.Lines.Any(l => l.Packing != null)) return plans;
        var rooms = command.Lines.Select(l => l.Source.Location.RoomId!.Value).Distinct().ToArray();
        if (!await db.BinsRunEntries.AsNoTracking().AnyAsync(b => rooms.Contains(b.RoomId) && b.RunAt > command.EffectiveAt
            && b.ActualRunId != null && !b.IsReversed && b.TransactionType == ActualRunTransactionTypes.Depletion, ct)) return plans;
        var batch = await new InventoryEvidenceLoader(db).LoadAsync(new(null, [.. rooms]) { VerifyOrigins = true }, now, ct);
        var affected = new HashSet<long>();
        foreach (var group in command.Lines.GroupBy(l => (l.Source.Location.RoomId, l.Source.Identity.Key)))
        {
            var e = batch.Positions.SingleOrDefault(x => x.Location.RoomId == group.Key.RoomId && x.Identity.Key == group.Key.Key);
            Require(e != null && group.All(l => l.Source.Location.WarehouseId == e.Location.WarehouseId
                && l.Source.ExpectedFingerprint == e.Watermark.Fingerprint
                && (l.Source.ExpectedVersions.IsDefaultOrEmpty || l.Source.ExpectedVersions.All(e.Watermark.Versions.Contains))),
                "Inventory changed. Refresh the packing preview.", InventoryCommandStatus.Stale);
            var later = e!.Ledger.Where(l => l.At > command.EffectiveAt && PackingPlan.IsAutomatic(l)).ToArray();
            if (later.Length == 0 || group.Any(l => l.Packing == null)) continue;
            Require(group.All(l => l.Source.Location.Custody == InventoryCustody.Room
                && l.Source.Identity.IsComplete && l.Source.Identity.Key == e.Identity.Key), PackingPlan.Mismatch);
            var position = InventoryAvailabilityResolver.Resolve(e, new() { IncludePacking = true, AllowIndependentCohorts = true });
            Require(position.IsOperable && position.AvailableQuantity >= group.Sum(l => (long)l.Quantity),
                $"Lot {e.Identity.Lot} lacks sufficient supported stock after later commitments.");
            var plan = PackingPlan.ForRun(position, command.EffectiveAt);
            var manual = group.First().Packing!.Manual;
            var error = plan.Allocate(group.Sum(l => l.Quantity), manual
                ? group.GroupBy(l => l.TreatmentSignature).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity)) : null, out var expected);
            Require(error == null, error ?? PackingPlan.Mismatch);
            // A correction can release a newer placement even when the replacement
            // fits surviving stock. Revisit the later allocation in both directions.
            var previousPosition = corrections?.GetValueOrDefault(position.PositionKey);
            var released = previousPosition != null && previousPosition.Placements
                .Skip(previousPosition.Current.Placements.Length).Any(old =>
                    expected.Where(old.Matches).Sum(q => q.Quantity) < old.Quantity);
            if (!released && !expected.Any(p => position.Placements.Where(p.Matches).Sum(q => q.Quantity) < p.Quantity)) continue;
            Require(!e.Applications.Any(a => a.AppliedAt > command.EffectiveAt || a.ReversedAt > command.EffectiveAt),
                $"Lot {e.Identity.Lot} has an intervening treatment. Review its original membership.");
            affected.UnionWith(later.Select(l => l.Id));
        }
        if (affected.Count == 0) return plans;
        var ids = affected.ToArray();
        var targets = await db.BinsRunEntries.Where(b => ids.Contains(b.InventoryAdjustmentId) && !b.IsReversed)
            .Select(b => b.ActualRunId).ToArrayAsync(ct);
        Require(targets.Length == ids.Length && targets.All(t => t != null), "Later packing history is incomplete.");
        var runs = await db.ActualRuns.Include(r => r.Revisions).Where(r => targets.Contains(r.Id))
            .OrderBy(r => r.RunAt).ThenBy(r => r.Id).ToListAsync(ct);
        Require(runs.Count == targets.Distinct().Count() && runs.Count <= 64, "Review the dependent production history before packing.");
        foreach (var run in runs)
        {
            var entries = await db.BinsRunEntries.AsNoTracking().Where(b => b.ActualRunId == run.Id && !b.IsReversed
                && b.TransactionType == ActualRunTransactionTypes.Depletion).OrderBy(b => b.Id).ToArrayAsync(ct);
            var original = await InventoryEvidenceLoader.ReadPackingAsync(db, entries.Select(b => b.InventoryAdjustmentId), ct);
            var previous = run.Revisions.Single(r => r.IsCurrent);
            Require(entries.Length > 0 && entries.All(b => b.WarehouseId == command.Lines[0].Source.Location.WarehouseId)
                && (run.RunFacilityWarehouseId == null || run.RunFacilityWarehouseId == command.Run?.FacilityWarehouseId),
                "Dependent production is outside this facility.");
            Require(run.Status == ActualRunStatuses.Active && run.RunAt > command.EffectiveAt
                && run.RunProjectionId == null && !await db.PackoutRuns.AnyAsync(p => p.ActualRunId == run.Id, ct)
                && entries.All(b => b.ActualRunRevisionId == previous.Id && !b.IsReconciled && b.RunAt == run.RunAt
                    && original.TryGetValue(b.InventoryAdjustmentId, out var slice)
                    && !slice.Explicit && slice.Portions.Sum(p => p.Quantity) == b.BinsRun
                    && (!affected.Contains(b.InventoryAdjustmentId) || !slice.Manual)),
                $"Run {run.Id} has protected allocation, facility or reporting evidence. Review its commitments.");
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{command.OperationKey}:accounting:{previous.Id}")))[..40];
            var revision = new InventoryCommand(key, InventoryCommandKind.ReviseRun, command.ActorId, run.RunAt,
                $"Chronological accounting revision of run {run.Id} revision {previous.RevisionNumber}", [],
                Run: run.RunFacilityWarehouseId is int warehouse ? new(warehouse, run.SalesDeskId, run.RunFacilityAssignmentSource!, run.Notes) : null,
                PhysicalParentId: run.Id, ExpectedParentVersion: run.ConcurrencyVersion);
            plans.Add(new(run, previous, revision, entries, original));
        }
        await Stage("ChronologyPlanned", db, attempt, ct);
        foreach (var item in plans.AsEnumerable().Reverse())
            await ReverseRunAsync(db, factory, item.Revision, now, attempt, ct);
        await Stage("ChronologyRestored", db, attempt, ct);
        return plans;
    }

    private async Task<List<string>> CompleteChronologyAsync(CropQcDbContext db, CanonicalProjectionFactory factory,
        InventoryCommand command, List<Rebooking> plans, DateTimeOffset now, int attempt, CancellationToken ct)
    {
        var summaries = new List<string>();
        foreach (var item in plans)
        {
            var run = item.Run;
            var revision = run.Revisions.Single(r => r.IsCurrent);
            var inputs = new List<(InventoryCommandLine Line, InventoryPositionEvidence Evidence, InventoryAvailabilityResult Result)>();
            var batch = await new InventoryEvidenceLoader(db).LoadAsync(new(null, [.. item.Entries.Select(b => b.RoomId).Distinct()])
            { VerifyOrigins = true }, now, ct);
            foreach (var group in item.Entries.GroupBy(b => (b.RoomId, b.GrowerLotId, b.FruitProfileId, b.CropYear, b.LotNumber)))
            {
                var k = group.Key;
                var e = batch.Positions.Single(x => x.Location.RoomId == k.RoomId && x.Identity.GrowerLotId == k.GrowerLotId
                    && x.Identity.FruitProfileId == k.FruitProfileId && x.Identity.CropYear == k.CropYear && x.Identity.Lot == k.LotNumber);
                var p = InventoryAvailabilityResolver.Resolve(e, new() { IncludePacking = true, AllowIndependentCohorts = true });
                var quantity = group.Sum(b => b.BinsRun);
                Require(p.IsOperable && p.AvailableQuantity >= quantity, $"Run {run.Id}, lot {k.LotNumber} cannot be funded.");
                var prior = group.Select(b => item.Original[b.InventoryAdjustmentId]).ToArray();
                var manual = prior[0].Manual;
                Require(prior.All(s => s.Manual == manual && s.Requested == quantity), "Original allocation method is inconsistent.");
                var plan = PackingPlan.ForRun(p, run.RunAt);
                var old = prior.SelectMany(s => s.Portions).ToArray();
                var error = plan.Allocate(quantity, manual ? old.GroupBy(q => q.Signature)
                    .ToDictionary(g => g.Key, g => g.Sum(q => q.Quantity)) : null, out var parts);
                Require(error == null, $"Run {run.Id}, lot {k.LotNumber}: {error}");
                var changed = old.Any(q => old.Where(q.Matches).Sum(x => x.Quantity) != parts.Where(q.Matches).Sum(x => x.Quantity));
                if (changed)
                {
                    Require(!manual && command.Lines.Any(l => l.Source.Location.RoomId == k.RoomId && l.Source.Identity.Key == e.Identity.Key),
                        $"Run {run.Id} requires a change to a protected allocation.");
                    summaries.Add($"Run {run.Id}, lot {k.LotNumber}: {quantity} bins reallocated. {p.AuthoritativeQuantity - quantity} remaining.");
                }
                foreach (var slice in parts.GroupBy(q => q.Signature))
                    inputs.Add((new(new(p.Identity, p.Location, p.Watermark.Fingerprint, []), slice.Sum(q => q.Quantity),
                        slice.Key, Packing: new(manual, quantity, [.. slice])), e, p));
            }
            var replacement = item.Revision with { Kind = InventoryCommandKind.Dump, Lines = [.. inputs.Select(x => x.Line)] };
            var effects = await ApplyAsync(db, factory, replacement, inputs, now, attempt, ct, run, revision, accountingOnly: true);
            Require(effects.Sum(x => x.Quantity) == item.Entries.Sum(b => b.BinsRun), "Revised production total changed.");
            var fresh = await db.BinsRunEntries.AsNoTracking().Where(b => b.ActualRunRevisionId == revision.Id
                && b.TransactionType == ActualRunTransactionTypes.Depletion).Select(b => b.InventoryAdjustmentId).ToArrayAsync(ct);
            var revised = await InventoryEvidenceLoader.ReadPackingAsync(db, fresh, ct);
            Require(revised.Count == fresh.Length && revised.Values.Sum(s => s.Portions.Sum(p => p.Quantity)) == item.Entries.Sum(b => b.BinsRun),
                "Revised allocation evidence is incomplete.");
            // Re-read the persisted effects, independently of the proposed allocation.
            var verifier = new InventoryEvidenceLoader(db) { VerifyDepletedIdentities = [.. inputs.Select(x => x.Evidence.Identity.Key)] };
            var verified = await verifier.LoadAsync(new(null, [.. item.Entries.Select(b => b.RoomId).Distinct()]) { VerifyOrigins = true }, now, ct);
            foreach (var group in inputs.GroupBy(x => x.Result.PositionKey))
            {
                var before = group.First().Result;
                var after = verified.Positions.Single(e => e.Location.RoomId == before.Location.RoomId && e.Identity.Key == before.Identity.Key);
                var replay = InventoryEventReplay.Replay(after);
                Require(after.OriginIssueCode == null && replay.QuantityConserved && replay.UnresolvedEvents.IsEmpty
                    && after.AuthoritativeQuantity == before.AuthoritativeQuantity - group.Sum(x => x.Line.Quantity)
                    && replay.Cohorts.Sum(c => c.Quantity) == after.AuthoritativeQuantity
                    && replay.Cohorts.All(c => c.State is "Untreated" or "Confirmed")
                    && after.Projections.Where(q => q.Disposition == "Current").Sum(q => q.Quantity) == after.AuthoritativeQuantity
                    && replay.Cohorts.GroupBy(c => c.Signature).All(g => g.Sum(c => c.Quantity)
                        == after.Projections.Where(q => q.Disposition == "Current" && q.Signature == g.Key).Sum(q => q.Quantity)),
                    $"Run {run.Id} failed independent placement and treatment verification.");
            }
            AddAudit(db, command, "AutomaticPackingRevision", $"revision:{revision.Id}",
                new { PreviousRevision = item.Previous.Id, item.Original },
                new { command.OperationKey, run.Id, Revision = revision.Id, Revised = revised, run.RunAt, run.CreatedByUserId }, now);
            Exceptions.ExceptionRecorder.QueueAccountingRevision(db, run.RunFacilityWarehouseId ?? item.Entries[0].WarehouseId,
                run.Id, item.Previous.Id, revision.Id, command.ActorId, now, command.OperationKey);
            await Stage("ChronologyReallocated", db, attempt, ct);
        }
        return summaries;
    }
}
