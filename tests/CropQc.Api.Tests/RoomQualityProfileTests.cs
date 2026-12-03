using System.Security.Claims;
using CropQc.Data;
using CropQc.Data.Entities;
using CropQc.Data.Inventory;
using CropQc.Shared.Inventory;
using CropQc.Shared.Storage;
using CropQc.Web.Auth;
using CropQc.Web.Models;
using CropQc.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Fixture = CropQc.Api.Tests.InventoryCommandTests.Fixture;

namespace CropQc.Api.Tests;

public sealed class RoomQualityProfileTests
{
    [InventoryPostgresFact]
    public async Task All_samples_use_measured_fruit_counts_receiving_starch_and_valid_commercial_gaps_without_writes()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var before = await f.Snapshot();
        var service = Dashboard(db);
        var home = await service.GetHomeDashboardAsync(new(), default);
        Assert.Null(home.DataWarning);
        var room = Assert.Single(home.RoomSummaries);
        var p = room.QualityProfile;
        Assert.Equal(57, p.CurrentBins);
        Assert.Equal(38, p.SizeRepresentedBins);
        Assert.Equal(19, p.SizeMissingBins);
        Assert.Equal(38, p.StarchRepresentedBins);
        Assert.Equal(19, p.StarchMissingBins);
        Assert.Equal(2.75m, p.ReceivingStarch); // Lot means 3.5 and 2, each with19 bins.
        Assert.Equal(new[] { 80, 88, 100, 113, 125 }, p.Sizes.Select(x => x.Size));
        Assert.Equal(new[] { 62.5m, 0m, 0m, 0m, 37.5m }, p.Sizes.Select(x => x.Percentage));
        Assert.Equal(6, p.ValidSizeFruitCount);
        Assert.Equal(3, p.SizeSampleCount);
        var detail = await service.GetRoomDetailAsync(9002, default);
        Assert.Null(detail.DataWarning);
        Assert.Equal(p.Sizes, detail.Summary!.QualityProfile.Sizes);
        var lot = Assert.Single(detail.CurrentLots, x => x.GrowerLotId == 100000);
        Assert.Equal(4, lot.QualityProfile.ValidSizeFruitCount);
        Assert.Equal(25m, lot.QualityProfile.Sizes[0].Percentage);
        Assert.Equal(75m, lot.QualityProfile.Sizes[^1].Percentage);
        Assert.Equal(3.5m, lot.QualityProfile.ReceivingStarch);
        Assert.Equal(4, lot.QualityProfile.StarchReadingCount);
        var missing = Assert.Single(detail.CurrentLots, x => x.GrowerLotId == 100002);
        Assert.Empty(missing.QualityProfile.Sizes);
        Assert.Null(missing.QualityProfile.ReceivingStarch);
        Assert.Equal(19, missing.QualityProfile.SizeMissingBins);
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task Canonical_variety_filters_keep_mixed_rooms_once_and_preserve_ranking_and_other_filters()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var honeycrisp = await db.FruitProfiles.SingleAsync(x => x.VarietyCode == "ORHC");
        var receipt = await db.Receipts.SingleAsync(x => x.Id == 100002);
        receipt.FruitProfileId = honeycrisp.Id;
        var ledger = await db.RoomInventoryAdjustments.SingleAsync(x => x.Id == 100002);
        ledger.FruitProfileId = honeycrisp.Id; ledger.VarietyCode = "ORHC";
        var segment = await db.TreatmentLineageSegments.SingleAsync(x => x.Id == 100002);
        segment.IdentityKey = new InventoryIdentity(2026, 100002, honeycrisp.Id, "CORPUS-100002", "CORPUS-100002", "ORHC", "Organic", true, "").Key;
        segment.FruitProfileId = honeycrisp.Id; segment.VarietyCodeSnapshot = "ORHC"; segment.IsOrganicSnapshot = true; segment.ProductionTypeSnapshot = "Organic";
        await db.SaveChangesAsync();
        var service = Dashboard(db);
        var all = await service.GetHomeDashboardAsync(new(), default);
        Assert.Null(all.DataWarning);
        Assert.Equal(2, all.VarietyOptions.Count);
        foreach (var option in all.VarietyOptions)
        {
            var filtered = await service.GetHomeDashboardAsync(new() { Variety = option.Key }, default);
            var rooms = await service.GetRoomsAsync(new() { Variety = option.Key }, default);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(filtered.RoomSummaries), System.Text.Json.JsonSerializer.Serialize(rooms.Rooms));
            Assert.Equal(all.RoomSummaries.Select(x => x.RoomId), filtered.RoomSummaries.Select(x => x.RoomId));
            var room = Assert.Single(filtered.RoomSummaries);
            Assert.Equal(57, room.CurrentBinsCount); // Filtering never truncates room composition or weights.
            Assert.Equal(2, room.VarietyColorSegments.Count);
            Assert.Equal(19, room.OrganicBins);
            Assert.Equal(38, room.ConventionalBins);
            Assert.Equal(all.RoomSummaries[0].AttentionSort, room.AttentionSort);
            Assert.Equal(all.RoomSummaries[0].RankingReason, room.RankingReason);
        }
        Assert.Empty((await service.GetHomeDashboardAsync(new() { Variety = "NONEXISTENT" }, default)).RoomSummaries);
        Assert.Empty((await service.GetHomeDashboardAsync(new() { Facility = "EBS" }, default)).RoomSummaries);
        var empty = await service.GetHomeDashboardAsync(new() { RoomStatus = "Empty" }, default);
        Assert.NotEmpty(empty.RoomSummaries);
        Assert.All(empty.RoomSummaries, x => { Assert.Equal(0, x.CurrentBinsCount); Assert.Empty(x.QualityProfile.Sizes); Assert.Null(x.QualityProfile.ReceivingStarch); });
    }

    [InventoryPostgresFact]
    public async Task Partial_and_cross_facility_transfers_reweight_current_rooms_without_duplicating_samples()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        db.Rooms.Add(new() { Id = 9008, WarehouseId = 1, Code = "EVANS-TEST", Name = "Evans analytics", CropQcRoomName = "EVANS-TEST" });
        await db.SaveChangesAsync();
        var sampleBefore = await f.Snapshot(SampleTables(db));
        var command = await MoveCommand(db, 100000, 9001, 9002, 9001, 9003, 8);
        Assert.Equal(InventoryCommandStatus.Committed, (await f.Execute(command)).Status);
        var service = Dashboard(db);
        var home = await service.GetHomeDashboardAsync(new(), default);
        Assert.Null(home.DataWarning);
        var source = home.RoomSummaries.Single(x => x.RoomId == 9002).QualityProfile;
        var destination = home.RoomSummaries.Single(x => x.RoomId == 9003).QualityProfile;
        Assert.Equal(49, source.CurrentBins);
        Assert.Equal(30, source.SizeRepresentedBins);
        Assert.Equal(8, destination.CurrentBins);
        Assert.Equal(25m, destination.Sizes[0].Percentage);
        Assert.Equal((11m * 25m + 19m * 100m) / 30m, source.Sizes[0].Percentage);
        Assert.Equal(4, destination.ValidSizeFruitCount);
        var onward = await MoveCommand(db, 100000, 9001, 9003, 1, 9008, 8);
        Assert.Equal(InventoryCommandStatus.Committed, (await f.Execute(onward)).Status);
        home = await service.GetHomeDashboardAsync(new(), default);
        Assert.DoesNotContain(home.RoomSummaries, x => x.RoomId == 9003);
        var cross = home.RoomSummaries.Single(x => x.RoomId == 9008);
        Assert.Equal("EBS", cross.Facility);
        Assert.Equal(8, cross.QualityProfile.CurrentBins);
        Assert.Equal(destination.Sizes, cross.QualityProfile.Sizes);
        Assert.Equal(57, home.RoomSummaries.Sum(x => x.CurrentBinsCount));
        var ebs = await service.GetHomeDashboardAsync(new() { Facility = "EBS", EbsLocation = "Evans", Variety = "GALA" }, default);
        Assert.Equal(9008, Assert.Single(ebs.RoomSummaries).RoomId);
        Assert.Empty((await service.GetHomeDashboardAsync(new() { Facility = "EBS", EbsLocation = "Lamb" }, default)).RoomSummaries);
        Assert.Equal(sampleBefore, await f.Snapshot(SampleTables(db)));
        var beforeReads = await f.Snapshot();
        var detail = await service.GetRoomDetailAsync(9008, default);
        Assert.Null(detail.DataWarning);
        Assert.Equal(cross.QualityProfile.Sizes, detail.Summary!.QualityProfile.Sizes);
        Assert.Equal(cross.QualityProfile.Sizes, Assert.Single(detail.CurrentLots).QualityProfile.Sizes);
        Assert.Equal(beforeReads, await f.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task Actual_run_and_cancellation_recompute_weights_and_preserve_receiving_measurements()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var command = await MoveCommand(db, 100000, 9001, 9002, 9001, 9003, 19);
        Assert.Equal(InventoryCommandStatus.Committed, (await f.Execute(command)).Status);
        var position = Assert.Single((await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db))
            .ResolveAsync(new(9001, [9003]), new(), DateTimeOffset.UtcNow)).Positions);
        var run = new InventoryCommand(Guid.NewGuid().ToString("N"), InventoryCommandKind.Dump, 8000,
            DateTimeOffset.UtcNow, "Disposable analytics run", [new(new(position.Identity, position.Location,
                position.Watermark.Fingerprint, position.Watermark.Versions), 19, "u")],
            Run: new(9001, await db.SalesDesks.Where(x => x.IsActive).Select(x => x.Id).FirstAsync(), "ExplicitSelection", null));
        var sampleBefore = await f.Snapshot(SampleTables(db));
        var executor = new InventoryCommandExecutor(f, null, new CanonicalRunExpectationWriter());
        var result = await executor.ExecuteAsync(run);
        Assert.True(result.Status == InventoryCommandStatus.Committed, result.Detail);
        var home = await Dashboard(db).GetHomeDashboardAsync(new(), default);
        Assert.DoesNotContain(home.RoomSummaries, x => x.RoomId == 9003);
        var source = home.RoomSummaries.Single(x => x.RoomId == 9002).QualityProfile;
        Assert.Equal(100m, Assert.Single(source.Sizes).Percentage);
        Assert.Equal(19, source.SizeMissingBins);
        var empty = await Dashboard(db).GetRoomDetailAsync(9003, default);
        Assert.Null(empty.DataWarning);
        Assert.Empty(empty.Summary!.QualityProfile.Sizes);
        Assert.Equal(0, empty.Summary.QualityProfile.CurrentBins);
        Assert.Null(empty.Summary.QualityProfile.ReceivingStarch);
        var actualRun = await db.ActualRuns.AsNoTracking().SingleAsync();
        var cancel = new InventoryCommand(Guid.NewGuid().ToString("N"), InventoryCommandKind.CancelRun, 8000,
            DateTimeOffset.UtcNow, "Disposable analytics cancellation", [], PhysicalParentId: actualRun.Id,
            ExpectedParentVersion: actualRun.ConcurrencyVersion);
        var reversed = await executor.ExecuteAsync(cancel);
        Assert.True(reversed.Status == InventoryCommandStatus.Committed, reversed.Detail);
        home = await Dashboard(db).GetHomeDashboardAsync(new(), default);
        Assert.Equal(57, home.RoomSummaries.Sum(x => x.CurrentBinsCount));
        Assert.Equal(25m, home.RoomSummaries.Single(x => x.RoomId == 9003).QualityProfile.Sizes[0].Percentage);
        Assert.Equal(sampleBefore, await f.Snapshot(SampleTables(db)));
    }

    [Fact]
    public void Unrounded_weights_and_duplicate_identity_evidence_are_combined_once()
    {
        var profile = new RoomQualityProfileViewModel
        {
            ValidSizeFruitCount = 3,
            EnteredFruitCount = 3,
            SizeSampleCount = 1,
            ReceivingStarch = 2m / 3m,
            StarchReadingCount = 3,
            Sizes = [new(80, 100m / 3m, 1), new(125, 200m / 3m, 2)]
        };
        var combined = RoomQualityProfileMath.Combine([("a", 60, profile), ("a", 40, profile), ("missing", 50, null)]);
        Assert.Equal(3, combined.ValidSizeFruitCount);
        Assert.Equal(1, combined.SizeSampleCount);
        Assert.Equal(100, combined.SizeRepresentedBins);
        Assert.Equal(50, combined.SizeMissingBins);
        Assert.Equal(100m / 3m, combined.Sizes[0].Percentage);
        Assert.Equal(2m / 3m, combined.ReceivingStarch);
        Assert.Equal(new[] { 80, 88, 100, 113, 125 }, combined.Sizes.Select(x => x.Size));
        Assert.Empty(RoomQualityProfileMath.Combine([("old", 0, profile)]).Sizes);
    }

    [InventoryPostgresFact]
    public async Task Missing_receiving_readings_do_not_use_storage_starch_or_hide_current_inventory()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var readings = await db.QcFruitReadings.Where(x => x.QcSample.ReceiptId == 100000
            && x.QcSample.SampleType.Name == "Receiving Sample").ToListAsync();
        foreach (var row in readings) row.StarchScaleValueId = null;
        await db.SaveChangesAsync();
        var home = await Dashboard(db).GetHomeDashboardAsync(new(), default);
        var p = Assert.Single(home.RoomSummaries).QualityProfile;
        Assert.Equal(2m, p.ReceivingStarch);
        Assert.Equal(19, p.StarchRepresentedBins);
        Assert.Equal(38, p.StarchMissingBins);
        Assert.Equal(38, p.SizeRepresentedBins);
        foreach (var sample in await db.QcSamples.ToListAsync()) sample.IsDeleted = true;
        await db.SaveChangesAsync();
        home = await Dashboard(db).GetHomeDashboardAsync(new(), default);
        p = Assert.Single(home.RoomSummaries).QualityProfile;
        Assert.Equal(57, p.CurrentBins);
        Assert.Equal(57, p.SizeMissingBins);
        Assert.Equal(57, p.StarchMissingBins);
        Assert.Null(p.ReceivingStarch);
        Assert.Empty(p.Sizes);
    }

    [InventoryPostgresFact]
    public async Task All_historical_valid_measurements_are_included_beyond_latest_sample_candidate_limit()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var receiving = await db.SampleTypes.SingleAsync(x => x.Name == "Receiving Sample");
        var starch = await db.StarchScaleValues.FirstAsync(x => x.Value == 2m);
        var sequence = await db.QcSamples.Where(x => x.ReceiptId == 100000).MaxAsync(x => x.SampleSequenceNumber);
        for (var i = 0; i < 501; i++)
        {
            var sample = new QcSample
            {
                ReceiptId = 100000,
                SampleTypeId = receiving.Id,
                SampleSequenceNumber = ++sequence,
                SampleTakenAt = DateTimeOffset.Parse("2026-08-01T12:00:00Z"),
                CreatedAt = DateTimeOffset.UtcNow,
                Status = "Complete",
                StarchStatus = "Complete",
                PhotoStatus = "Pending",
                EmailStatus = "Not sent"
            };
            sample.FruitReadings.Add(new() { RowNumber = 1, SizeCategory = 100, SizeStatus = "Sized", StarchScaleValueId = starch.Id, CreatedAt = DateTimeOffset.UtcNow });
            db.QcSamples.Add(sample);
        }
        await db.SaveChangesAsync();
        var p = Assert.Single((await Dashboard(db).GetHomeDashboardAsync(new(), default)).RoomSummaries).QualityProfile;
        Assert.Equal(507, p.ValidSizeFruitCount);
        Assert.Equal(504, p.SizeSampleCount);
        Assert.Equal(501, p.Sizes.Single(x => x.Size == 100).MeasuredFruitCount);
        Assert.Equal((501m / 505m) * 50m, p.Sizes.Single(x => x.Size == 100).Percentage);
    }

    [InventoryPostgresFact]
    public async Task All_receipt_sample_types_contribute_sizes_but_field_and_storage_starch_stay_excluded()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        // Load existing samples so the fixture helper continues each receipt's sequence.
        await db.QcSamples.LoadAsync();
        var line = await db.SampleTypes.SingleAsync(x => x.Name == "Line QC Sample");
        var door = await db.SampleTypes.SingleAsync(x => x.Name == "Door Sample");
        var field = await db.SampleTypes.SingleAsync(x => x.Name == "Field Sample");
        var four = await db.StarchScaleValues.FirstAsync(x => x.Value == 4m);
        AddSample(db, 100000, line.Id, [125, 125], four.Id);
        AddSample(db, 100000, door.Id, [100], four.Id);
        AddSample(db, 100000, field.Id, [198], four.Id); // Even a malformed receipt-backed Field Sample stays isolated.
        AddSample(db, 100000, field.Id, [216], four.Id);
        db.QcSamples.Local.Last().ReceiptId = null;
        await db.SaveChangesAsync();
        var before = await f.Snapshot();
        var p = Assert.Single((await Dashboard(db).GetHomeDashboardAsync(new(), default)).RoomSummaries).QualityProfile;
        Assert.Equal(9, p.ValidSizeFruitCount);
        Assert.Equal(5, p.SizeSampleCount);
        Assert.Equal(2.75m, p.ReceivingStarch);
        Assert.Equal(6, p.StarchReadingCount);
        Assert.Equal(new[] { 80, 88, 100, 113, 125 }, p.Sizes.Select(x => x.Size));
        Assert.Equal(1, p.Sizes.Single(x => x.Size == 100).MeasuredFruitCount);
        Assert.Equal(5, p.Sizes.Single(x => x.Size == 125).MeasuredFruitCount);
        Assert.Equal((100m / 7m + 100m) / 2m, p.Sizes[0].Percentage, 20);
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task Selected_variety_remains_visible_when_the_facility_has_no_matching_inventory()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var before = await f.Snapshot();
        var service = Dashboard(db);
        var all = await service.GetHomeDashboardAsync(new(), default);
        var selected = Assert.Single(all.VarietyOptions).Key;
        var emptyFacility = await service.GetHomeDashboardAsync(new() { Facility = "EBS", EbsLocation = "Evans", Variety = selected }, default);
        Assert.Null(emptyFacility.DataWarning);
        Assert.Empty(emptyFacility.RoomSummaries);
        Assert.Equal(selected, emptyFacility.RoomSummaryFilter.Variety);
        Assert.Contains(emptyFacility.VarietyOptions, x => x.Key == selected);
        var returned = await service.GetHomeDashboardAsync(new() { Facility = "WP", Variety = selected }, default);
        Assert.Equal(57, Assert.Single(returned.RoomSummaries).CurrentBinsCount);
        Assert.Contains(returned.VarietyOptions, x => x.Key == selected);
        Assert.Equal(before, await f.Snapshot());
    }

    internal static async Task<Fixture> Seed()
    {
        var f = await Fixture.Create(3);
        await using var db = f.CreateDbContext();
        var receiving = await db.SampleTypes.FirstAsync(x => x.Name == "Receiving Sample");
        var door = await db.SampleTypes.FirstAsync(x => x.Name == "Door Sample");
        var two = await db.StarchScaleValues.FirstAsync(x => x.Value == 2m);
        var four = await db.StarchScaleValues.FirstAsync(x => x.Value == 4m);
        AddSample(db, 100000, receiving.Id, [80], two.Id);
        AddSample(db, 100000, receiving.Id, [125, 125, 125], four.Id);
        AddSample(db, 100000, door.Id, [null, 81], four.Id); // Storage starch is never a receiving baseline;81 is not a commercial class.
        AddSample(db, 100001, receiving.Id, [80, 80], two.Id);
        AddSample(db, 100000, receiving.Id, [198], four.Id, deleted: true);
        await db.SaveChangesAsync();
        // Initialize established master-data aliases before taking read-only history fingerprints.
        await new CanonicalGrowerService(db).LoadResolutionSetAsync(default);
        return f;
    }

    internal static void AddSample(CropQcDbContext db, long receiptId, int sampleType, int?[] sizes, int starch, bool deleted = false)
    {
        var sample = new QcSample
        {
            ReceiptId = receiptId,
            SampleTypeId = sampleType,
            SampleTakenAt = DateTimeOffset.Parse("2026-09-01T12:00:00Z"),
            CreatedAt = DateTimeOffset.UtcNow,
            IsDeleted = deleted,
            SampleSequenceNumber = db.QcSamples.Local.Count(x => x.ReceiptId == receiptId) + 1,
            Status = "Partial",
            StarchStatus = "Partial",
            PhotoStatus = "Pending",
            EmailStatus = "Not sent"
        };
        foreach (var size in sizes)
            sample.FruitReadings.Add(new() { RowNumber = sample.FruitReadings.Count + 1, SizeCategory = size, SizeStatus = size is null ? "Pending" : "Sized", StarchScaleValueId = starch, CreatedAt = DateTimeOffset.UtcNow });
        if (sample.FruitReadings.Count < 50)
            sample.FruitReadings.Add(new() { RowNumber = sample.FruitReadings.Count + 1, SizeStatus = "Pending", CreatedAt = DateTimeOffset.UtcNow }); // Untouched placeholder is not a measurement.
        db.QcSamples.Add(sample);
    }

    internal static async Task<InventoryCommand> MoveCommand(CropQcDbContext db, int lotId, int fromWarehouse, int fromRoom, int toWarehouse, int toRoom, int bins)
    {
        var p = (await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db))
            .ResolveAsync(new(fromWarehouse, [fromRoom]), new(), DateTimeOffset.UtcNow)).Positions.Single(x => x.Identity.GrowerLotId == lotId);
        return new(Guid.NewGuid().ToString("N"), InventoryCommandKind.DirectTransfer, 8000, DateTimeOffset.UtcNow,
            "Disposable quality attribution", [new(new(p.Identity, p.Location, p.Watermark.Fingerprint, p.Watermark.Versions), bins, "u", new(toWarehouse, toRoom))]);
    }

    private static IReadOnlyDictionary<string, string> SampleTables(CropQcDbContext db) =>
        db.Model.GetEntityTypes().Select(x => x.GetTableName()!).Distinct()
            .ToDictionary(x => x, x => x is "QcSamples" or "QcFruitReadings" or "QcFruitDefects" or "Receipts" ? "true" : "false");

    internal static DashboardDataService Dashboard(CropQcDbContext db)
    {
        var config = new ConfigurationBuilder().Build();
        return new(db, null!, new FileStorageOptions(), new EmailOptions(), null!, new GoogleAuthenticationOptions(), null!, null!,
            new QcPhotoRequirementPolicy(), null!, new CropYearService(db, config),
            new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, "canonical-test@example.invalid")], "Test")) } },
            config, NullLogger<DashboardDataService>.Instance, new UserAccessService(db, config));
    }
}
