using System.Collections.Immutable;

namespace CropQc.Shared.Inventory;

public sealed record PackingPortion(string Signature, int Quantity, DateTimeOffset? First, DateTimeOffset? Last, long? ReceiptId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? LedgerId { get; init; }
    public bool Matches(PackingPortion other) => Signature == other.Signature && First == other.First
        && Last == other.Last && ReceiptId == other.ReceiptId
        && (LedgerId == null || other.LedgerId == null || LedgerId == other.LedgerId);
}
public sealed record PackingSlice(bool Manual, int Requested, ImmutableArray<PackingPortion> Portions)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Explicit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Method => Explicit ? "Legacy" : Manual ? "Manual" : "Automatic";
}
public sealed record PackingTier(ImmutableArray<PackingPortion> Portions);
public sealed record PackingPlan(ImmutableArray<PackingTier> Tiers)
{
    public const string Unordered = "Room placement order cannot distinguish these treatment groups. Enter a manual split only if known, or ask an administrator to review arrivals.";
    public const string Mismatch = "Allocation mismatch. Use whole bins within each available group and match the requested total.";

    public string? Conflict { get; init; }
    private ImmutableArray<PackingPortion> Current { get; init; } = [];
    public int Limit(PackingPortion part) => Conflict == null ? part.Quantity :
        Math.Min(part.Quantity, Current.Where(p => p.Matches(part)).Sum(p => p.Quantity));

    // The surviving pool already excludes manual, legacy and physical commitments.
    // Add back only the automatic portions under consideration, then spend them
    // at their own cutoffs. This is a proposal, never authoritative inventory.
    public static string? ReplanReleased(ImmutableArray<PackingPortion> available, InventoryLedgerEvidence[] subsequent,
        out ImmutableArray<PackingPortion> remainder, out HashSet<long> changed, out List<PackingPortion> allocated,
        IEnumerable<PackingPortion>? reserved = null)
    {
        remainder = available;
        changed = [];
        allocated = [];
        if (subsequent.Length == 0) return null;
        if (subsequent.Any(l => !IsAutomatic(l))) return "Review the original packing method.";
        var pool = available.Concat(subsequent.SelectMany(l => l.Packing!.Portions)).ToList();
        if (reserved != null && !Subtract(pool, reserved)) return "Review the earlier packing allocation.";
        foreach (var group in subsequent.GroupBy(l => l.At).OrderBy(g => g.Key))
        {
            var old = group.SelectMany(l => l.Packing!.Portions).ToArray();
            var eligible = pool.Where(p => p.Last <= group.Key).ToArray();
            var plan = FromPortions(eligible);
            var error = plan.Allocate(old.Sum(p => p.Quantity), null, out var parts);
            if (error != null) return $"Review packing at {group.Key:u}. {error}";
            if (old.Any(p => old.Where(p.Matches).Sum(x => x.Quantity) != parts.Where(p.Matches).Sum(x => x.Quantity)))
                changed.UnionWith(group.Select(l => l.Id));
            allocated.AddRange(parts);
            if (!Subtract(pool, parts)) return "Review the original placement evidence.";
        }
        remainder = [.. pool];
        return null;
    }

    private static PackingPlan FromPortions(IEnumerable<PackingPortion> parts) =>
        Build(parts.Select(p => new InventoryTreatmentSlice(p.Signature, "", p.Quantity,
            InventoryConfidence.Proven, [], [], [])), parts);

    private static bool Subtract(List<PackingPortion> pool, IEnumerable<PackingPortion> parts)
    {
        foreach (var part in parts)
        {
            var left = part.Quantity;
            foreach (var match in pool.Where(part.Matches).ToArray())
            {
                pool.Remove(match);
                var amount = Math.Min(left, match.Quantity);
                if (match.Quantity > amount) pool.Add(match with { Quantity = match.Quantity - amount });
                left -= amount;
                if (left == 0) break;
            }
            if (left != 0) return false;
        }
        return true;
    }

    // Cut on physical time only after loading and proving the full recorded history.
    // Keep the original recording order inside the cut. A historical claim must
    // fit the surviving placement or a supported later Automatic commitment.
    // The writer must restore and re-prove those commitments before spending.
    public static PackingPlan ForRun(InventoryAvailabilityResult position, DateTimeOffset at,
        ImmutableArray<InventoryTreatmentSlice>? creditedSlices = null,
        ImmutableArray<PackingPortion>? creditedParts = null, ImmutableArray<long>? own = null)
    {
        var parts = creditedParts ?? position.Placements;
        var current = Build(creditedSlices ?? position.TreatmentSlices, parts);
        if (position.PackingEvidence is not { } evidence)
            return new([]) { Conflict = "Missing room history. Reconcile the source before packing." };
        var ledger = evidence.Ledger.Where(l => !evidence.ExcludedFromReplay(l.Id)
            && !(l.VoidedRunLeg && l.Kind is "BinsRun" or "BinsRunReversal")
            && own?.Contains(l.Id) != true).ToArray();
        // Moving a correction past another run must preview that run first.
        var originalAt = evidence.Ledger.Where(l => own?.Contains(l.Id) == true).Select(l => (DateTimeOffset?)l.At).Min();
        var crossed = ledger.Where(l => originalAt < l.At && l.At <= at && IsAutomatic(l)).ToArray();
        var error = ReplanReleased(parts, crossed, out parts, out var changed, out var consumed);
        if (error != null) return new([]) { Conflict = error };
        if (changed.Count != 0)
        {
            current = FromPortions(parts);
            ledger = ledger.Except(crossed).ToArray();
        }
        var later = ledger.Where(l => (l.PhysicalPlacementAt ?? l.At) > at).ToArray();
        var treatments = evidence.Applications.Where(a => a.AppliedAt > at || a.ReversedAt > at).ToArray();
        if (later.Length == 0 && treatments.Length == 0 && ledger.All(l => !l.UnverifiedPlacement))
            return current;

        var conflicts = later.Select(l => $"{l.Kind} ledger {l.Id} ({l.PhysicalPlacementAt ?? l.At:u})")
            .Concat(treatments.Select(a => $"application {a.Id} ({(a.AppliedAt > at ? a.AppliedAt : a.ReversedAt):u})"))
            .Concat(ledger.Where(l => l.UnverifiedPlacement).Select(l => $"unverified placement ledger {l.Id}"));
        var detail = $"Reconcile inventory at packing time. Check {string.Join(", ", conflicts)}.";
        var rows = ledger.Except(later).ToImmutableArray();
        var historical = InventoryEventReplay.Replay(evidence with
        {
            Ledger = rows,
            AuthoritativeQuantity = rows.Sum(l => l.Quantity),
            Applications = evidence.Applications.Where(a => a.AppliedAt <= at)
                .Select(a => a.ReversedAt > at ? a with { ReversedAt = null } : a).ToImmutableArray()
        });
        if (!historical.QuantityConserved || !historical.UnresolvedEvents.IsEmpty
            || historical.Cohorts.Any(c => c.PlacementUnknown || c.LatestArrivalAt > at || c.State == "Unknown"))
            return new([]) { Conflict = $"{detail} {string.Join(" ", historical.UnresolvedEvents)}" };
        var flexible = later.Where(IsAutomatic).SelectMany(l => l.Packing!.Portions);
        var supported = parts.AddRange(flexible);
        var historicalParts = historical.Cohorts.Select(c => new PackingPortion(c.Signature, c.Quantity,
            c.ArrivedAt, c.LatestArrivalAt, c.ReceiptId)
        { LedgerId = c.PlacementLedgerId }).ToArray();
        // Reserve exact protected portions, never the entire treatment group.
        foreach (var reserved in later.Where(l => l.ActivePacking && !IsAutomatic(l) && l.Packing != null)
            .SelectMany(l => l.Packing!.Portions))
        {
            var matches = historicalParts.Where(p => p.Matches(reserved)).ToArray();
            if (matches.Length != 1 || matches[0].Quantity < reserved.Quantity) continue;
            var index = Array.IndexOf(historicalParts, matches[0]);
            historicalParts[index] = matches[0] with { Quantity = matches[0].Quantity - reserved.Quantity };
        }
        var free = historicalParts.Where(p => p.Quantity > 0).ToList();
        if (changed.Count != 0 && !Subtract(free, consumed)) return new([]) { Conflict = detail };
        return Build(free.Select(p => new InventoryTreatmentSlice(p.Signature, "", p.Quantity,
            InventoryConfidence.Proven, [], [], [])), free) with
        { Current = supported, Conflict = detail };
    }

    public static bool IsAutomatic(InventoryLedgerEvidence l) => l.Kind == "BinsRun" && l.ActivePacking
        && !l.VoidedRunLeg && l.Packing is { Manual: false, Explicit: false } saved
        && !saved.Portions.IsDefaultOrEmpty && saved.Portions.All(p => p.Quantity > 0 && p.First != null && p.Last != null)
        && saved.Portions.Sum(p => (long)p.Quantity) == -l.Quantity;

    // Overlapping surviving arrival ranges form a single unordered tier.
    // Only identical instants may be split by the approved accounting keys.
    public static PackingPlan Build(IEnumerable<InventoryTreatmentSlice> slices, IEnumerable<PackingPortion> placements)
    {
        var available = slices.Where(s => s.Quantity > 0 && s.Confidence == InventoryConfidence.Proven)
            .GroupBy(s => s.Signature).ToDictionary(g => g.Key, g => g.Sum(s => s.Quantity));
        var parts = placements.GroupBy(p => (p.Signature, p.First, p.Last, p.ReceiptId, p.LedgerId))
            .Select(g => g.First() with { Quantity = g.Sum(p => p.Quantity) }).ToArray();
        if (parts.Any(p => !available.ContainsKey(p.Signature) || p.First == null || p.Last == null)
            || available.Any(g => parts.Where(p => p.Signature == g.Key).Sum(p => p.Quantity) != g.Value))
            return new([new(available.Select(g => new PackingPortion(g.Key, g.Value, null, null, null)).ToImmutableArray())]);
        var tiers = ImmutableArray.CreateBuilder<PackingTier>();
        var current = new List<PackingPortion>();
        DateTimeOffset? first = null;
        foreach (var part in parts.OrderByDescending(p => p.Last))
        {
            if (part.Last < first)
            {
                tiers.Add(new([.. current]));
                current.Clear();
                first = null;
            }
            current.Add(part);
            if (first == null || part.First < first) first = part.First;
        }
        if (current.Count > 0) tiers.Add(new([.. current]));
        // Only exact physical ties qualify. A range is not an instant.
        var ordered = ImmutableArray.CreateBuilder<PackingTier>();
        foreach (var tier in tiers)
        {
            var members = tier.Portions;
            if (members.Length < 2 || members.Any(p => p.First != p.Last || p.First != members[0].First))
            {
                ordered.Add(tier);
                continue;
            }
            var receipts = members.All(p => p.ReceiptId.HasValue);
            if (!receipts && members.Any(p => !p.LedgerId.HasValue))
            {
                ordered.Add(tier);
                continue;
            }
            foreach (var group in members.GroupBy(p => receipts ? p.ReceiptId : p.LedgerId).OrderBy(g => g.Key))
                ordered.Add(new([.. group]));
        }
        return new(ordered.ToImmutable());
    }

    public string? Allocate(int requested, IReadOnlyDictionary<string, int>? manual, out PackingPortion[] result)
    {
        result = [];
        var all = Tiers.SelectMany(t => t.Portions).ToArray();
        var available = all.Sum(p => p.Quantity);
        if (requested <= 0) return Mismatch;
        if (requested > available) return Conflict ?? $"Requested {requested} bins, only {available} eligible. Reduce the quantity or reconcile inventory before packing.";
        if (manual != null && (manual.Sum(g => (long)g.Value) != requested
            || manual.Any(g => g.Value < 0 || g.Value > 0 && !all.Any(p => p.Signature == g.Key)
                || g.Value > all.Where(p => p.Signature == g.Key).Sum(p => p.Quantity)))) return Conflict ?? Mismatch;
        var remaining = requested;
        var selected = new List<PackingPortion>();
        foreach (var tier in Tiers)
        {
            if (remaining == 0) break;
            var groups = tier.Portions.GroupBy(p => p.Signature).ToArray();
            // A sole proven treatment pool needs no ordering decision. Keep its
            // unknown placement and ancestry null after an identity correction.
            if (manual == null && groups.Length > 1 && tier.Portions.Any(p => p.First == null || p.Last == null)) return Unordered;
            if (manual == null && groups.Length > 1 && remaining < tier.Portions.Sum(p => p.Quantity)) return Unordered;
            foreach (var group in groups)
            {
                var needed = manual == null ? remaining : manual.GetValueOrDefault(group.Key)
                    - selected.Where(s => s.Signature == group.Key).Sum(s => s.Quantity);
                foreach (var part in group)
                {
                    if (needed <= 0) break;
                    var take = Math.Min(needed, part.Quantity);
                    if (take > Limit(part)) return Conflict ?? Mismatch;
                    selected.Add(part with { Quantity = take });
                    remaining -= take;
                    needed -= take;
                }
            }
        }
        if (remaining != 0) return Mismatch;
        result = [.. selected];
        return null;
    }
}
