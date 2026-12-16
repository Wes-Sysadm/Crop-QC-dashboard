using System.Collections.Immutable;

namespace CropQc.Shared.Inventory;

public sealed record PackingPortion(string Signature, int Quantity, DateTimeOffset? First, DateTimeOffset? Last, long? ReceiptId);
public sealed record PackingSlice(bool Manual, int Requested, ImmutableArray<PackingPortion> Portions);
public sealed record PackingTier(ImmutableArray<PackingPortion> Portions);
public sealed record PackingPlan(ImmutableArray<PackingTier> Tiers)
{
    public const string Unordered = "Room placement order cannot distinguish these treatment groups. Enter a manual split only if known, or ask an administrator to review arrivals.";
    public const string Mismatch = "Allocation mismatch. Use whole bins within each available group and match the requested total.";

    // Overlapping surviving arrival ranges form a single unordered tier.
    // No database ID, audit clock or treatment date breaks a physical tie.
    public static PackingPlan Build(IEnumerable<InventoryTreatmentSlice> slices, IEnumerable<PackingPortion> placements)
    {
        var available = slices.Where(s => s.Quantity > 0 && s.Confidence == InventoryConfidence.Proven)
            .GroupBy(s => s.Signature).ToDictionary(g => g.Key, g => g.Sum(s => s.Quantity));
        var parts = placements.GroupBy(p => (p.Signature, p.First, p.Last, p.ReceiptId))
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
        return new(tiers.ToImmutable());
    }

    public string? Allocate(int requested, IReadOnlyDictionary<string, int>? manual, out PackingPortion[] result)
    {
        result = [];
        var all = Tiers.SelectMany(t => t.Portions).ToArray();
        var available = all.Sum(p => p.Quantity);
        if (requested <= 0) return Mismatch;
        if (requested > available) return $"Requested {requested} bins, only {available} eligible. Reduce the quantity or reconcile inventory before packing.";
        if (manual != null && (manual.Sum(g => (long)g.Value) != requested
            || manual.Any(g => g.Value < 0 || !all.Any(p => p.Signature == g.Key)
                || g.Value > all.Where(p => p.Signature == g.Key).Sum(p => p.Quantity)))) return Mismatch;
        var remaining = requested;
        var selected = new List<PackingPortion>();
        foreach (var tier in Tiers)
        {
            if (remaining == 0) break;
            var groups = tier.Portions.GroupBy(p => p.Signature).ToArray();
            if (manual == null && groups.Length > 1 && remaining < tier.Portions.Sum(p => p.Quantity)) return Unordered;
            foreach (var group in groups)
            {
                var needed = manual == null ? remaining : manual.GetValueOrDefault(group.Key)
                    - selected.Where(s => s.Signature == group.Key).Sum(s => s.Quantity);
                foreach (var part in group)
                {
                    if (needed <= 0) break;
                    var take = Math.Min(needed, part.Quantity);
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
