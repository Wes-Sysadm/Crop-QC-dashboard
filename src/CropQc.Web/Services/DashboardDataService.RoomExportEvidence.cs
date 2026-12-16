using CropQc.Shared;
using CropQc.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Web.Services;

public sealed partial class DashboardDataService
{
    // Uncapped history, batched SQL aggregates: independent of export scope and number of rooms.
    // No inventory arithmetic or writes; called inside the existing read-only MVCC snapshot.
    private async Task<Dictionary<string, (RoomExportPressure Pressure, IReadOnlyList<RoomExportInspection> Inspections)>> LoadRoomExportEvidenceAsync(
        IReadOnlyList<CanonicalQcFruitIdentity> targets, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, (RoomExportPressure, IReadOnlyList<RoomExportInspection>)>(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0) return result;
        var headers = await CanonicalQcFruitIdentity.FilterReceiptSamples(dbContext.QcSamples.AsNoTracking(), targets)
            .Where(x => x.SampleType.Name != "Field Sample")
            .Select(x => new DashboardQcSampleHeader(x.Id, x.Receipt!.GrowerLotId,
                x.Receipt.GrowerNumber ?? x.Receipt.LotCode, x.Receipt.LotCode, x.Receipt.FruitProfileId,
                x.Receipt.CropYear, x.Receipt.FruitProfile.VarietyCode, x.Receipt.FruitProfile.ProductionType,
                x.Receipt.FruitProfile.IsOrganic, x.SampleTakenAt, x.SampleType.Name))
            .ToListAsync(cancellationToken);
        var ids = headers.Select(x => x.Id).ToList();
        var readings = await dbContext.QcFruitReadings.AsNoTracking().Where(x => ids.Contains(x.QcSampleId))
            .GroupBy(x => x.QcSampleId).Select(g => new
            {
                SampleId = g.Key,
                Pressure = g.Average(x => x.Pressure1Lbs != null && x.Pressure2Lbs != null
                    ? (x.Pressure1Lbs + x.Pressure2Lbs) / 2m : x.Pressure1Lbs ?? x.Pressure2Lbs),
                Inspected = g.Count(x => x.DefectsInspected),
                Uninspected = g.Count(x => !x.DefectsInspected && (x.SizeCategory != null || x.WeightGrams != null
                    || x.StarchScaleValueId != null || x.Pressure1Lbs != null || x.Pressure2Lbs != null || x.GradeId != null || x.Defects.Any())),
                MissingDenominator = g.Any(x => !x.DefectsInspected && x.Defects.Any())
            }).ToDictionaryAsync(x => x.SampleId, cancellationToken);
        // Separate query prevents the many-to-many defect join from multiplying fruit/pressure counts.
        var defects = await dbContext.QcFruitDefects.AsNoTracking().Where(x => ids.Contains(x.QcFruitReading.QcSampleId))
            .GroupBy(x => new { x.QcFruitReading.QcSampleId, x.DefectTypeId, x.DefectType.Name })
            .Select(g => new { SampleId = g.Key.QcSampleId, g.Key.DefectTypeId, g.Key.Name, Count = g.Select(x => x.QcFruitReadingId).Distinct().Count() })
            .ToListAsync(cancellationToken);
        var defectsBySample = defects.ToLookup(x => x.SampleId);
        foreach (var target in targets)
        {
            var matching = CanonicalQcFruitIdentity.ResolveUnambiguous(target, headers, x => x.Identity)
                .DistinctBy(x => x.Id).OrderByDescending(x => x.SampleTakenAt).ThenByDescending(x => x.Id).ToList();
            var pressureSamples = matching.Where(x => x.SampleType is "Receiving Sample" or "Door Sample" or "Lot Sample")
                .Select(x => new { Header = x, Value = RoundOrNull(readings.GetValueOrDefault(x.Id)?.Pressure) }).ToList();
            // Latest receiving sample remains the baseline even if it has no pressure measurement.
            var receiving = pressureSamples.FirstOrDefault(x => x.Header.SampleType == "Receiving Sample")?.Value;
            var current = pressureSamples.FirstOrDefault(x => x.Value is not null);
            decimal? Change(int days)
            {
                if (current is null) return null;
                var prior = pressureSamples.Where(x => x.Value is not null)
                    .Select(x => new { Sample = x, Days = (current.Header.SampleTakenAt - x.Header.SampleTakenAt).TotalDays })
                    .Where(x => x.Days >= (days == 30 ? 21 : days) && x.Days <= days * 1.5)
                    .OrderBy(x => Math.Abs(x.Days - days)).ThenByDescending(x => x.Sample.Header.SampleTakenAt)
                    .ThenByDescending(x => x.Sample.Header.Id).FirstOrDefault();
                if (prior is null) return null;
                // Preserve the approved 21–45-day normalized 30-day method. Longer intervals
                // require at least the full interval; normalize down from real history, never extrapolate.
                return days == 30
                    ? WeightedStatistics.NormalizeChangeToThirtyDays(current.Value!.Value, prior.Sample.Value!.Value, prior.Days)
                    : (current.Value!.Value - prior.Sample.Value!.Value) * days / (decimal)prior.Days;
            }
            var inspections = matching.Select(h =>
            {
                var row = readings.GetValueOrDefault(h.Id);
                return new RoomExportInspection(h.Id, row?.Inspected ?? 0,
                    row is null || row.Inspected == 0 || row.Uninspected > 0, row?.MissingDenominator ?? false,
                    defectsBySample[h.Id].Select(d => new RoomExportDefect(d.DefectTypeId, d.Name, d.Count)).ToList());
            }).ToList();
            result[target.LookupKey] = (new(receiving, current?.Value, Change(30), Change(60), Change(90), current?.Value - receiving), inspections);
        }
        return result;
    }
}
