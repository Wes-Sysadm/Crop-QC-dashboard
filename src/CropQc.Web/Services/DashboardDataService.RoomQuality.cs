using CropQc.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Web.Services;

public sealed partial class DashboardDataService
{
    // All valid samples, not the capped latest-sample selector used by operational rankings.
    // Aggregate in SQL; query count does not grow per room or lot. Field Samples are excluded.
    private async Task<IReadOnlyDictionary<string, RoomQualityProfileViewModel>> LoadRoomQualityProfilesAsync(
        IReadOnlyList<CanonicalQcFruitIdentity> targets, CancellationToken cancellationToken)
    {
        if (targets.Count == 0) return new Dictionary<string, RoomQualityProfileViewModel>();
        var headers = await CanonicalQcFruitIdentity.FilterReceiptSamples(dbContext.QcSamples.AsNoTracking(), targets)
            .Where(x => x.SampleType.Name != "Field Sample")
            .Select(x => new DashboardQcSampleHeader(x.Id, x.Receipt!.GrowerLotId,
                x.Receipt.GrowerNumber ?? x.Receipt.LotCode, x.Receipt.LotCode, x.Receipt.FruitProfileId,
                x.Receipt.CropYear, x.Receipt.FruitProfile.VarietyCode, x.Receipt.FruitProfile.ProductionType,
                x.Receipt.FruitProfile.IsOrganic, x.SampleTakenAt, x.SampleType.Name))
            .ToListAsync(cancellationToken);
        var ids = headers.Select(x => x.Id).Distinct().ToList();
        var rows = await dbContext.QcFruitReadings.AsNoTracking()
            .Where(x => ids.Contains(x.QcSampleId)
                && (x.SizeCategory != null || x.WeightGrams != null || x.StarchScaleValueId != null
                    || x.Pressure1Lbs != null || x.Pressure2Lbs != null || x.GradeId != null || x.Defects.Any()))
            .GroupBy(x => new { x.QcSampleId, x.SizeCategory })
            .Select(g => new
            {
                SampleId = g.Key.QcSampleId,
                Size = g.Key.SizeCategory,
                FruitCount = g.Count(),
                StarchCount = g.Count(x => x.StarchScaleValue != null),
                StarchSum = g.Sum(x => x.StarchScaleValue == null ? 0m : x.StarchScaleValue.Value)
            }).ToListAsync(cancellationToken);
        var bySample = rows.ToLookup(x => x.SampleId);
        var result = new Dictionary<string, RoomQualityProfileViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets.DistinctBy(x => x.LookupKey))
        {
            var matching = CanonicalQcFruitIdentity.ResolveUnambiguous(
                target, headers, x => x.Identity).DistinctBy(x => x.Id).ToList();
            var allRows = matching.SelectMany(x => bySample[x.Id]).ToList();
            var validRows = allRows.Where(x => x.Size is int size && ProjectionDistributionMath.SizeDisplayOrder.Contains(size)).ToList();
            var counts = validRows.GroupBy(x => x.Size!.Value).ToDictionary(g => g.Key, g => g.Sum(x => x.FruitCount));
            var validCount = counts.Values.Sum();
            var receiving = matching.Where(x => x.SampleType == "Receiving Sample").SelectMany(x => bySample[x.Id]).ToList();
            var starchCount = receiving.Sum(x => x.StarchCount);
            result[target.LookupKey] = new RoomQualityProfileViewModel
            {
                ValidSizeFruitCount = validCount,
                EnteredFruitCount = allRows.Sum(x => x.FruitCount),
                SizeSampleCount = validRows.Select(x => x.SampleId).Distinct().Count(),
                StarchReadingCount = starchCount,
                ReceivingStarch = starchCount == 0 ? null : receiving.Sum(x => x.StarchSum) / starchCount,
                Sizes = RoomQualityProfileMath.DisplaySizes(counts.Keys)
                    .Select(size => new RoomQualitySizePoint(size, counts.GetValueOrDefault(size) * 100m / validCount, counts.GetValueOrDefault(size))).ToList()
            };
        }
        return result;
    }

    private async Task AttachRoomQualityAsync(
        IReadOnlyList<RoomSummaryItemViewModel> summaries,
        IReadOnlyList<DashboardInventorySnapshot> lots,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, RoomQualityProfileViewModel>? loadedProfiles = null)
    {
        var profiles = loadedProfiles ?? await LoadRoomQualityProfilesAsync(lots.Select(x => x.QcIdentity)
            .Where(x => x is not null).Select(x => x!).DistinctBy(x => x.LookupKey).ToList(), cancellationToken);
        var byRoom = lots.ToLookup(x => x.RoomId);
        foreach (var summary in summaries)
        {
            summary.QualityProfile = RoomQualityProfileMath.Combine(byRoom[summary.RoomId]
                .Select(x => (x.QcIdentityKey, x.CurrentBins, profiles.GetValueOrDefault(x.QcIdentityKey))));
            // Attention scores were calculated before this display-only profile is attached.
            summary.AverageStarch = summary.QualityProfile.ReceivingStarch;
            summary.ReceivingStarchRepresentedBins = summary.QualityProfile.StarchRepresentedBins;
            summary.ReceivingStarchMissingBins = summary.QualityProfile.StarchMissingBins;
        }
    }
}

public static class RoomQualityProfileMath
{
    public static IEnumerable<int> DisplaySizes(IEnumerable<int> sizes)
    {
        var valid = sizes.Where(ProjectionDistributionMath.SizeDisplayOrder.Contains).ToList();
        return valid.Count == 0 ? [] : ProjectionDistributionMath.SizeDisplayOrder.Where(x => x >= valid.Min() && x <= valid.Max());
    }

    public static RoomQualityProfileViewModel Combine(
        IEnumerable<(string Identity, int Bins, RoomQualityProfileViewModel? Profile)> sources)
    {
        // A lot split across status/receipt rows retains one measured-fruit evidence count.
        var lots = sources.Where(x => x.Bins > 0).GroupBy(x => x.Identity)
            .Select(g => (Bins: g.Sum(x => x.Bins), Profile: g.First().Profile)).ToList();
        var sized = lots.Where(x => x.Profile?.ValidSizeFruitCount > 0).ToList();
        var starched = lots.Where(x => x.Profile?.ReceivingStarch is not null).ToList();
        var sizeBins = sized.Sum(x => x.Bins);
        var starchBins = starched.Sum(x => x.Bins);
        return new RoomQualityProfileViewModel
        {
            CurrentBins = lots.Sum(x => x.Bins),
            SizeRepresentedBins = sizeBins,
            StarchRepresentedBins = starchBins,
            ReceivingStarch = starchBins == 0 ? null : starched.Sum(x => x.Bins * x.Profile!.ReceivingStarch!.Value) / starchBins,
            ValidSizeFruitCount = sized.Sum(x => x.Profile!.ValidSizeFruitCount),
            EnteredFruitCount = lots.Sum(x => x.Profile?.EnteredFruitCount ?? 0),
            SizeSampleCount = sized.Sum(x => x.Profile!.SizeSampleCount),
            StarchReadingCount = starched.Sum(x => x.Profile!.StarchReadingCount),
            Sizes = DisplaySizes(sized.SelectMany(x => x.Profile!.Sizes).Where(x => x.MeasuredFruitCount > 0).Select(x => x.Size))
                .Select(size => new RoomQualitySizePoint(size,
                    sized.Sum(x => x.Bins * (x.Profile!.Sizes.FirstOrDefault(p => p.Size == size)?.Percentage ?? 0m)) / sizeBins,
                    sized.Sum(x => x.Profile!.Sizes.FirstOrDefault(p => p.Size == size)?.MeasuredFruitCount ?? 0))).ToList()
        };
    }
}
