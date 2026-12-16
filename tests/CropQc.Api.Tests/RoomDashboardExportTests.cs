using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text.Json;

using CropQc.Data;
using CropQc.Data.Entities;
using CropQc.Data.Inventory;
using CropQc.Shared.Inventory;
using CropQc.Web.Controllers;
using CropQc.Web.Models;
using CropQc.Web.Services;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;
using ExcelDataReader;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;
using static CropQc.Api.Tests.RoomQualityProfileTests;
using Fixture = CropQc.Api.Tests.InventoryCommandTests.Fixture;

namespace CropQc.Api.Tests;

public sealed class RoomDashboardExportTests(ITestOutputHelper output)
{
    static RoomDashboardExportTests() => System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

    [InventoryPostgresFact]
    public async Task All_ignores_filters_filtered_preserves_mixed_room_and_empty_is_not_all()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var honeycrisp = await db.FruitProfiles.SingleAsync(x => x.VarietyCode == "ORHC");
        (await db.Receipts.SingleAsync(x => x.Id == 100002)).FruitProfileId = honeycrisp.Id;
        var ledger = await db.RoomInventoryAdjustments.SingleAsync(x => x.Id == 100002);
        ledger.FruitProfileId = honeycrisp.Id; ledger.VarietyCode = "ORHC";
        var segment = await db.TreatmentLineageSegments.SingleAsync(x => x.Id == 100002);
        segment.IdentityKey = new InventoryIdentity(2026, 100002, honeycrisp.Id, "CORPUS-100002", "CORPUS-100002", "ORHC", "Organic", true, "").Key;
        segment.FruitProfileId = honeycrisp.Id; segment.VarietyCodeSnapshot = "ORHC"; segment.IsOrganicSnapshot = true; segment.ProductionTypeSnapshot = "Organic";
        await db.SaveChangesAsync();
        var before = await f.Snapshot();
        var service = Dashboard(db);
        var hidden = new RoomSummaryFilterForm { Facility = "EBS", EbsLocation = "Lamb", Variety = "NO_MATCH", RoomStatus = "Empty" };
        var all = (await service.GetRoomDashboardExportAsync(RoomExportScope.All, hidden, null, default))!;
        var home = await service.GetHomeDashboardAsync(new() { RoomStatus = "All" }, default);
        Assert.Equal(home.RoomSummaries.Select(x => x.RoomId), all.Rooms.Select(x => x.RoomId));
        Assert.Equal(57, all.Rooms.Sum(x => x.CurrentBinsCount));
        Assert.Equal("All", all.Filter.Facility);
        Assert.Contains(all.Rooms, x => x.RoomId == 9003 && x.CurrentBinsCount == 0);
        Assert.Equal(2, all.Rooms.Single(x => x.RoomId == 9002).VarietyColorSegments.Count);
        foreach (var variety in all.Rooms.Single(x => x.RoomId == 9002).VarietyColorSegments.Select(x => x.VarietyKey))
        {
            var filter = new RoomSummaryFilterForm { Facility = "WP", Variety = variety };
            var expected = await service.GetHomeDashboardAsync(filter, default);
            var actual = (await service.GetRoomDashboardExportAsync(RoomExportScope.Filtered, filter, null, default))!;
            Assert.Equal(expected.RoomSummaries.Select(x => x.RoomId), actual.Rooms.Select(x => x.RoomId));
            var room = Assert.Single(actual.Rooms);
            Assert.Equal(57, room.CurrentBinsCount);
            Assert.Equal(2, room.VarietyColorSegments.Count);
            Assert.Equal(3, actual.Lots.Count);
            Assert.Equal(room.CurrentBinsCount, actual.Lots.Sum(x => x.Lot.CurrentBins));
        }
        var none = (await service.GetRoomDashboardExportAsync(RoomExportScope.Filtered, hidden, null, default))!;
        Assert.Empty(none.Rooms); Assert.Empty(none.Lots);
        using var workbook = SpreadsheetDocument.Open(new MemoryStream(RoomDashboardWorkbook.Build(none)), false);
        Assert.Contains("No rooms match", Sheet(workbook, "Room QC Summary").Worksheet.InnerText);
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task Single_room_workbook_reuses_profiles_and_has_numeric_cells_and_valid_print_settings()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var before = await f.Snapshot();
        var service = Dashboard(db);
        var snapshot = (await service.GetRoomDashboardExportAsync(RoomExportScope.Room,
            new() { Facility = "EBS", Variety = "NO_MATCH", RoomStatus = "Empty" }, 9002, default))!;
        Assert.Equal(9002, Assert.Single(snapshot.Rooms).RoomId);
        var detail = await service.GetRoomDetailAsync(9002, default);
        Assert.Null(detail.DataWarning);
        Assert.Equal(JsonSerializer.Serialize(detail.Summary!.QualityProfile), JsonSerializer.Serialize(snapshot.Rooms[0].QualityProfile));
        foreach (var item in snapshot.Lots)
        {
            var lot = detail.CurrentLots.Single(x => x.InventoryKey == item.Lot.InventoryKey);
            Assert.Equal(JsonSerializer.Serialize(lot.QualityProfile), JsonSerializer.Serialize(item.Lot.QualityProfile));
        }
        var bytes = RoomDashboardWorkbook.Build(snapshot);
        using var document = SpreadsheetDocument.Open(new MemoryStream(bytes), false);
        Assert.Equal("Room QC Summary", Assert.Single(document.WorkbookPart!.Workbook.Sheets!.Elements<Sheet>()).Name!.Value);
        var errors = new OpenXmlValidator().Validate(document).Select(x => x.Description + " " + x.Path?.XPath).ToList();
        Assert.True(errors.Count == 0, string.Join("; ", errors));
        Assert.Empty(document.WorkbookPart.ExternalWorkbookParts);
        var summary = Sheet(document, "Room QC Summary");
        Assert.Equal("57", Cell(summary, "G12").CellValue!.Text);
        Assert.Equal(CellValues.Number, Cell(summary, "G12").DataType!.Value);
        Assert.Null(Cell(summary, "H9").CellValue);
        Assert.Equal(8d, summary.Worksheet.Descendants<Pane>().Single().VerticalSplit!.Value);
        Assert.Equal(4d, summary.Worksheet.Descendants<Pane>().Single().HorizontalSplit!.Value);
        Assert.NotNull(summary.Worksheet.GetFirstChild<AutoFilter>());
        Assert.True(summary.Worksheet.GetFirstChild<SheetProtection>()!.Sort!.Value);
        Assert.False(summary.Worksheet.GetFirstChild<SheetProtection>()!.AutoFilter!.Value);
        Assert.Equal(new[] { "80", "88", "100", "113", "125" }, summary.Worksheet.Descendants<Row>().ElementAt(7).Elements<Cell>().Skip(13).Take(5).Select(x => x.InnerText));
        Assert.Equal("0", Cell(summary, "O9").CellValue!.Text);
        Assert.Equal("4", Cell(summary, "M9").CellValue!.Text);
        Assert.Equal("6", Cell(summary, "M12").CellValue!.Text);
        Assert.Null(summary.DrawingsPart);
        var setup = summary.Worksheet.GetFirstChild<PageSetup>()!;
        Assert.Equal(3u, setup.PaperSize!.Value);
        Assert.Equal(OrientationValues.Landscape, setup.Orientation!.Value);
        Assert.Equal(1u, setup.FitToWidth!.Value); Assert.Equal(0u, setup.FitToHeight!.Value);
        Assert.Contains(document.WorkbookPart.Workbook.DefinedNames!.Elements<DefinedName>(), x => x.Name == "_xlnm.Print_Titles" && x.Text == "'Room QC Summary'!$7:$8");
        using var reader = ExcelReaderFactory.CreateReader(new MemoryStream(bytes));
        var sheets = 0;
        do { sheets++; while (reader.Read()) { } } while (reader.NextResult());
        Assert.Equal(1, sheets);
        Assert.Equal(before, await f.Snapshot());
        if (Environment.GetEnvironmentVariable("CROPQC_EXPORT_TEST_ARTIFACTS") is { Length: > 0 } path)
        {
            Directory.CreateDirectory(path); await File.WriteAllBytesAsync(Path.Combine(path, "representative-room.xlsx"), bytes);
        }
    }

    [InventoryPostgresFact]
    public async Task Transfer_weights_location_filters_and_fresh_requests_follow_authoritative_inventory()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        db.Rooms.Add(new() { Id = 9008, WarehouseId = 1, Code = "EVANS-EXPORT", Name = "Evans export", SubLocation = "Evans" });
        await db.SaveChangesAsync();
        var service = Dashboard(db);
        var initial = (await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9002, default))!;
        Assert.Equal(InventoryCommandStatus.Committed, (await f.Execute(await MoveCommand(db, 100000, 9001, 9002, 1, 9008, 8))).Status);
        var filter = new RoomSummaryFilterForm { Facility = "EBS", EbsLocation = "Evans", Variety = "GALA" };
        var destination = (await service.GetRoomDashboardExportAsync(RoomExportScope.Filtered, filter, null, default))!;
        var room = Assert.Single(destination.Rooms);
        Assert.Equal(9008, room.RoomId); Assert.Equal(8, room.CurrentBinsCount);
        Assert.Equal(25m, room.QualityProfile.Sizes[0].Percentage);
        Assert.Equal(3.5m, room.QualityProfile.ReceivingStarch);
        Assert.Equal(4, room.QualityProfile.ValidSizeFruitCount);
        filter.EbsLocation = "Lamb";
        Assert.Empty((await service.GetRoomDashboardExportAsync(RoomExportScope.Filtered, filter, null, default))!.Rooms);
        var source = (await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9002, default))!;
        Assert.Equal(49, source.Rooms[0].CurrentBinsCount);
        Assert.Equal(57, initial.Rooms[0].CurrentBinsCount);
        Assert.Equal((11m * 25m + 19m * 100m) / 30m, source.Rooms[0].QualityProfile.Sizes[0].Percentage);
        Assert.Equal(19, source.Rooms[0].QualityProfile.SizeMissingBins);
        Assert.True(source.AsOfUtc >= initial.AsOfUtc);
    }

    [InventoryPostgresFact]
    public async Task Empty_room_and_independent_missing_starch_size_do_not_fabricate_zero_measurements()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var receiving = await db.SampleTypes.FirstAsync(x => x.Name == "Receiving Sample");
        var line = await db.SampleTypes.FirstAsync(x => x.Name == "Line QC Sample");
        var four = await db.StarchScaleValues.FirstAsync(x => x.Value == 4m);
        AddSample(db, 100002, receiving.Id, [null], four.Id); // starch only
        await db.SaveChangesAsync();
        var service = Dashboard(db);
        var starchOnly = (await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9002, default))!;
        Assert.Equal(38, starchOnly.Rooms[0].QualityProfile.SizeRepresentedBins);
        Assert.Equal(57, starchOnly.Rooms[0].QualityProfile.StarchRepresentedBins);
        AddSample(db, 100002, line.Id, [150], four.Id); // valid line size, not receiving starch
        await db.SaveChangesAsync();
        var populated = (await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9002, default))!;
        Assert.Equal(57, populated.Rooms[0].QualityProfile.SizeRepresentedBins);
        // Third lot contributes its line size and receiving-only starch, independently of original two lots.
        var third = populated.Lots.Single(x => x.Lot.GrowerLotId == 100002).Lot.QualityProfile;
        Assert.Equal(1, third.ValidSizeFruitCount); Assert.Equal(1, third.StarchReadingCount);
        Assert.Equal(4m, third.ReceivingStarch);
        var empty = (await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9003, default))!;
        Assert.Empty(empty.Lots); Assert.Null(empty.Rooms[0].QualityProfile.ReceivingStarch);
        using var document = SpreadsheetDocument.Open(new MemoryStream(RoomDashboardWorkbook.Build(empty)), false);
        Assert.Empty(new OpenXmlValidator().Validate(document));
        Assert.Null(Sheet(document, "Room QC Summary").DrawingsPart);
        Assert.Contains("EMPTY ROOM", Sheet(document, "Room QC Summary").Worksheet.InnerText);
        Assert.Null(await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, -1, default));
        Assert.Null(await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, 999999, default));
    }

    [InventoryPostgresFact]
    public async Task Concurrent_transfer_commits_without_blocking_and_export_keeps_one_read_only_snapshot()
    {
        await using var f = await Seed();
        await using var writer = f.CreateDbContext();
        var move = await MoveCommand(writer, 100000, 9001, 9002, 9001, 9003, 8);
        var observer = new SnapshotObserver(async () => Assert.Equal(InventoryCommandStatus.Committed, (await f.Execute(move)).Status));
        await using var db = new CropQcDbContext(new DbContextOptionsBuilder<CropQcDbContext>().UseNpgsql(f.Connection).AddInterceptors(observer).Options);
        var snapshot = (await Dashboard(db).GetRoomDashboardExportAsync(RoomExportScope.All, null, null, default))!;
        Assert.True(observer.Fired);
        Assert.Equal(57, snapshot.Rooms.Single(x => x.RoomId == 9002).CurrentBinsCount);
        Assert.Equal(57, snapshot.Lots.Where(x => x.Lot.RoomId == 9002).Sum(x => x.Lot.CurrentBins));
        Assert.Equal(0, snapshot.Rooms.Single(x => x.RoomId == 9003).CurrentBinsCount);
        await using var fresh = f.CreateDbContext();
        var after = (await Dashboard(fresh).GetRoomDashboardExportAsync(RoomExportScope.All, null, null, default))!;
        Assert.Equal(49, after.Rooms.Single(x => x.RoomId == 9002).CurrentBinsCount);
        Assert.Equal(8, after.Rooms.Single(x => x.RoomId == 9003).CurrentBinsCount);
        Assert.Contains(observer.Commands, x => x == "SET TRANSACTION READ ONLY");
        Assert.DoesNotContain(observer.Commands, x => x.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) || x.Contains("FOR UPDATE"));
    }

    [InventoryPostgresFact]
    public async Task Bounded_query_count_and_editable_workbook_on_large_history()
    {
        await using var f = await Fixture.Create(120);
        await using (var seed = f.CreateDbContext())
        {
            var receiving = await seed.SampleTypes.FirstAsync(x => x.Name == "Receiving Sample");
            var two = await seed.StarchScaleValues.FirstAsync(x => x.Value == 2m);
            for (var i = 0; i < 120; i++)
                for (var sample = 0; sample < 5; sample++)
                    AddSample(seed, 100000 + i, receiving.Id, Enumerable.Repeat<int?>(sample % 2 == 0 ? 80 : 125, 50).ToArray(), two.Id);
            await seed.SaveChangesAsync();
        }
        var observer = new SnapshotObserver();
        await using var db = new CropQcDbContext(new DbContextOptionsBuilder<CropQcDbContext>().UseNpgsql(f.Connection).AddInterceptors(observer).Options);
        var allocatedBefore = GC.GetTotalAllocatedBytes();
        var watch = Stopwatch.StartNew();
        var snapshot = (await Dashboard(db).GetRoomDashboardExportAsync(RoomExportScope.All, null, null, default))!;
        var readMs = watch.ElapsedMilliseconds;
        var bytes = RoomDashboardWorkbook.Build(snapshot);
        output.WriteLine($"120 lots / 600 samples / 30,000 size readings: queries={observer.Commands.Count}, readMs={readMs}, totalMs={watch.ElapsedMilliseconds}, bytes={bytes.Length}, allocatedBytes={GC.GetTotalAllocatedBytes() - allocatedBefore}");
        Assert.Equal(120, snapshot.Lots.Count);
        Assert.Equal(2280, snapshot.Rooms.Sum(x => x.CurrentBinsCount));
        Assert.Equal(30000, snapshot.Rooms.Sum(x => x.QualityProfile.ValidSizeFruitCount));
        Assert.True(observer.Commands.Count < 100, $"Unexpected query growth: {observer.Commands.Count}");
        using var reader = ExcelReaderFactory.CreateReader(new MemoryStream(bytes));
        Assert.True(reader.Read());
    }

    [InventoryPostgresFact]
    public async Task Download_routes_enforce_existing_permissions_and_render_applied_filter_links()
    {
        await using var f = await Seed();
        await using (var db = f.CreateDbContext())
        {
            var role = await db.UserRoles.Where(x => x.UserId == 8000).Select(x => x.Role).SingleAsync();
            role.PageAccesses.Add(new() { AreaKey = ApplicationAreas.Dashboard, AccessLevel = "View" });
            role.PageAccesses.Add(new() { AreaKey = ApplicationAreas.Rooms, AccessLevel = "View" });
            db.Users.Add(new() { Id = 8001, Email = "no-export@example.invalid", DisplayName = "No access" });
            await db.SaveChangesAsync();
        }
        await using var host = new ExportHost(f.Connection);
        using var client = host.Client("canonical-test@example.invalid");
        var before = await f.Snapshot();
        var dashboard = await client.GetStringAsync("/?Facility=WP&Variety=GALA&RoomStatus=WithFruit");
        Assert.Contains("Export All Rooms", dashboard); Assert.Contains("Export Filtered Rooms", dashboard);
        Assert.Contains("/Dashboard/Rooms/9002/Export", dashboard);
        Assert.Contains("Export/Filtered?Facility=WP", dashboard);
        Assert.Contains("Variety=GALA", dashboard);
        Assert.Contains("Expand size and starch profile", dashboard); Assert.Contains("Open full room details", dashboard);
        foreach (var url in new[] { "/Dashboard/Rooms/Export/All?Facility=EBS&Variety=NONE", "/Dashboard/Rooms/Export/Filtered?Facility=WP&Variety=GALA", "/Dashboard/Rooms/9002/Export", "/Dashboard/Rooms/9003/Export" })
        {
            using var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(RoomDashboardWorkbook.ContentType, response.Content.Headers.ContentType!.MediaType);
            Assert.EndsWith(".xlsx", response.Content.Headers.ContentDisposition!.FileNameStar!);
            using var workbook = SpreadsheetDocument.Open(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), false);
            Assert.Single(workbook.WorkbookPart!.Workbook.Sheets!.ChildElements);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/Dashboard/Rooms/999999/Export")).StatusCode);
        using var anonymous = host.Client(null); using var forbidden = host.Client("no-export@example.invalid");
        foreach (var url in new[] { "/Dashboard/Rooms/Export/All", "/Dashboard/Rooms/Export/Filtered", "/Dashboard/Rooms/9002/Export" })
        {
            Assert.Contains("Login", (await anonymous.GetAsync(url)).Headers.Location!.ToString());
            Assert.Contains("AccessDenied", (await forbidden.GetAsync(url)).Headers.Location!.ToString());
        }
        Assert.Equal(before, await f.Snapshot());
    }

    [Fact]
    public void Text_is_literal_and_filenames_are_safe_without_external_formulas()
    {
        var snapshot = new RoomDashboardExportSnapshot(DateTimeOffset.UtcNow, RoomExportScope.Room, new(),
            [new() { Facility = "EBS", RoomCode = "../BAD:NAME?", RoomName = "=HYPERLINK(\"https://example.invalid\")", CurrentBinsCount = 0 }], []);
        Assert.DoesNotContain("/", RoomDashboardWorkbook.FileName(snapshot));
        Assert.DoesNotContain(":", RoomDashboardWorkbook.FileName(snapshot));
        using var workbook = SpreadsheetDocument.Open(new MemoryStream(RoomDashboardWorkbook.Build(snapshot)), false);
        Assert.Empty(workbook.WorkbookPart!.WorksheetParts.SelectMany(x => x.Worksheet.Descendants<CellFormula>()));
        Assert.Equal(CellValues.InlineString, Cell(Sheet(workbook, "Room QC Summary"), "B9").DataType!.Value);
    }

    [InventoryPostgresFact]
    public async Task Supported_pressure_history_preserves_thirty_days_and_independent_weighting()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var receiving = await db.SampleTypes.FirstAsync(x => x.Name == "Receiving Sample");
        var door = await db.SampleTypes.FirstAsync(x => x.Name == "Door Sample");
        var line = await db.SampleTypes.FirstAsync(x => x.Name == "Line QC Sample");
        var end = DateTimeOffset.Parse("2026-12-15T12:00:00Z");
        QcSample Pressure(long receipt, int days, decimal? p1, decimal? p2, int type)
        {
            var sample = new QcSample
            {
                ReceiptId = receipt,
                SampleTypeId = type,
                SampleTakenAt = end.AddDays(-days),
                CreatedAt = end,
                SampleSequenceNumber = 100 + db.QcSamples.Local.Count,
                Status = "Partial",
                StarchStatus = "Pending",
                PhotoStatus = "Pending",
                EmailStatus = "Not sent"
            };
            sample.FruitReadings.Add(new() { RowNumber = 1, Pressure1Lbs = p1, Pressure2Lbs = p2, SizeStatus = "Pending", CreatedAt = end });
            db.QcSamples.Add(sample); return sample;
        }
        Pressure(100000, 100, 19m, 21m, receiving.Id);
        Pressure(100000, 90, 19m, null, door.Id);
        Pressure(100000, 60, 18m, null, door.Id);
        Pressure(100000, 25, 17m, null, door.Id);
        var current = Pressure(100000, 0, 14m, 18m, door.Id);
        current.FruitReadings.Add(new() { RowNumber = 2, Pressure1Lbs = 16m, SizeStatus = "Pending", CreatedAt = end });
        Pressure(100000, -1, 99m, null, line.Id); // Line samples do not become current storage pressure.
        Pressure(100000, 1, 99m, null, door.Id).IsDeleted = true;
        Pressure(100001, 59, 10m, null, receiving.Id);
        Pressure(100001, 30, 12m, null, door.Id);
        Pressure(100001, 0, 12m, null, door.Id);
        Pressure(100002, 0, null, null, receiving.Id);
        await db.SaveChangesAsync();
        var before = await f.Snapshot();
        var service = Dashboard(db);
        var all = (await service.GetRoomDashboardExportAsync(RoomExportScope.All, null, null, default))!;
        var single = (await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9002, default))!;
        Assert.Equal(all.Lots.Select(x => x.Pressure), single.Lots.Select(x => x.Pressure));
        var first = single.Lots.Single(x => x.Lot.GrowerLotId == 100000).Pressure;
        Assert.Equal(new RoomExportPressure(20m, 16m, -1.2m, -2m, -3m, -4m), first);
        var second = single.Lots.Single(x => x.Lot.GrowerLotId == 100001).Pressure;
        Assert.Equal(new RoomExportPressure(10m, 12m, 0m, null, null, 2m), second);
        var combined = RoomExportMath.WeightedPressure(single.Lots);
        Assert.Equal(new RoomExportPressure(15m, 14m, -.6m, -2m, -3m, -1m), combined);
        Assert.Equal(single.Rooms[0].MonthOverMonthPressureChangeLbs, combined.Change30);
        using var doc = SpreadsheetDocument.Open(new MemoryStream(RoomDashboardWorkbook.Build(single)), false);
        Assert.Empty(new OpenXmlValidator().Validate(doc));
        var headers = Sheet(doc, "Room QC Summary").Worksheet.Descendants<Row>().ElementAt(7).Elements<Cell>().Select(x => x.InnerText).ToList();
        Assert.Equal(new[] { "Facility", "Room", "Grower", "Lot", "Variety", "Organic /\nConventional", "Current Bins", "Receiving Pressure (lb)", "Current Pressure (lb)", "30-Day Change (lb)", "60-Day Change (lb)", "90-Day Change (lb)", "Since Receiving (lb)", "Receiving Starch", "Total Fruit Sized", "80", "88", "100", "113", "125", "Total Fruit Inspected", "Defects" }, headers);
        Assert.Equal(before, await f.Snapshot());
        // Newer receiving with missing pressure must not silently fall back to an older baseline.
        Pressure(100001, -2, null, null, receiving.Id);
        await db.SaveChangesAsync();
        var changed = (await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9002, default))!.Lots.Single(x => x.Lot.GrowerLotId == 100001).Pressure;
        Assert.Null(changed.Receiving); Assert.Null(changed.SinceReceiving); Assert.Equal(12m, changed.Current);

        if (Environment.GetEnvironmentVariable("CROPQC_EXPORT_TEST_ARTIFACTS") is { Length: > 0 } path)
        {
            Directory.CreateDirectory(path);
            await File.WriteAllBytesAsync(Path.Combine(path, "historical-pressure-all.xlsx"), RoomDashboardWorkbook.Build(all));
            await File.WriteAllBytesAsync(Path.Combine(path, "historical-pressure-room.xlsx"), RoomDashboardWorkbook.Build(single));
        }
    }

    [InventoryPostgresFact]
    public async Task Defect_inspections_count_actual_fruit_not_sizes_and_preserve_incomplete_evidence()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var types = await db.DefectTypes.OrderBy(x => x.Id).Take(2).ToListAsync();
        var samples = await db.QcSamples.Include(x => x.FruitReadings).Where(x => !x.IsDeleted && x.ReceiptId == 100000).OrderBy(x => x.Id).ToListAsync();
        var row = samples[0].FruitReadings.First();
        row.DefectsInspected = true;
        row.Defects.Add(new() { DefectTypeId = types[0].Id });
        // The schema also enforces uniqueness of (fruit, classification). Different defects must not multiply fruit counts.
        row.Defects.Add(new() { DefectTypeId = types[1].Id }); // Multiple different defects on one fruit.
        var inspectedOnly = samples[0].FruitReadings.Last();
        inspectedOnly.DefectsInspected = true; // No sizing, pressure or starch required.
        var next = samples[1].FruitReadings.First();
        next.DefectsInspected = true; next.Defects.Add(new() { DefectTypeId = types[0].Id });
        var clean = await db.QcFruitReadings.Where(x => x.QcSample.ReceiptId == 100001 && x.StarchScaleValueId != null).ToListAsync();
        foreach (var fruit in clean) fruit.DefectsInspected = true;
        await db.SaveChangesAsync();
        var before = await f.Snapshot();
        var snapshot = (await Dashboard(db).GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9002, default))!;
        var first = snapshot.Lots.Single(x => x.Lot.GrowerLotId == 100000);
        var result = RoomExportMath.InspectionSummary(first.Inspections);
        Assert.Equal(3, result.Inspected); Assert.Equal(4, first.Lot.QualityProfile.ValidSizeFruitCount);
        Assert.Contains($"{types[0].Name} 2/3", result.Text); Assert.Contains($"{types[1].Name} 1/3", result.Text);
        Assert.Contains("Inspection incomplete", result.Text);
        var completed = RoomExportMath.InspectionSummary(snapshot.Lots.Single(x => x.Lot.GrowerLotId == 100001).Inspections);
        Assert.Equal(2, completed.Inspected); Assert.Equal("", completed.Text);
        Assert.Equal(((int?)null, "No QC"), RoomExportMath.InspectionSummary(snapshot.Lots.Single(x => x.Lot.GrowerLotId == 100002).Inspections));
        Assert.Equal(result, RoomExportMath.InspectionSummary(first.Inspections.Concat(first.Inspections)));
        Assert.Equal(before, await f.Snapshot());
        next.DefectsInspected = false; // Legacy classification without a reliable completion flag.
        await db.SaveChangesAsync();
        var legacy = (await Dashboard(db).GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9002, default))!.Lots.Single(x => x.Lot.GrowerLotId == 100000);
        var unknown = RoomExportMath.InspectionSummary(legacy.Inspections);
        Assert.Equal(2, unknown.Inspected); Assert.Contains($"{types[0].Name} 2", unknown.Text);
        Assert.Contains("denominator unavailable", unknown.Text); Assert.DoesNotContain("/2", unknown.Text);
    }

    [Fact]
    public void Subtotal_metrics_use_separate_coverage_and_shared_inspections_are_not_multiplied()
    {
        var lots = new[] {
            new RoomExportLot(new() { CurrentBins = 10 }, null) { Pressure = new(20, 18, -1, null, null, -2) },
            new RoomExportLot(new() { CurrentBins = 30 }, null) { Pressure = new(null, 16, null, -3, null, null) },
            new RoomExportLot(new() { CurrentBins = 60 }, null) { Pressure = new(10, null, 0, null, -5, null) } };
        var p = RoomExportMath.WeightedPressure(lots);
        Assert.Equal(800m / 70m, p.Receiving); Assert.Equal(16.5m, p.Current);
        Assert.Equal(-10m / 70m, p.Change30); Assert.Equal(-3m, p.Change60); Assert.Equal(-5m, p.Change90); Assert.Equal(-2m, p.SinceReceiving);
        RoomExportInspection evidence = new(1, 1, false, false, [new(1, "Bruising", 1), new(2, "Rot", 1)]);
        Assert.Equal(((int?)1, "Bruising 1/1, Rot 1/1"), RoomExportMath.InspectionSummary([evidence, evidence]));
        Assert.Equal(((int?)null, "No QC (inspection incomplete)"), RoomExportMath.InspectionSummary([new(2, 0, true, false, [])]));
    }
    [Fact]
    public void Representative_synthetic_workbooks_cover_dynamic_columns_and_multi_room_layout()
    {
        var rooms = Enumerable.Range(1, 6).Select(i => new RoomSummaryItemViewModel { RoomId = i, Facility = i <= 2 ? "EBS" : "WP", RoomCode = $"SYN-{i:00}" }).ToList();
        var lots = new List<RoomExportLot>();
        for (var i = 0; i < 18; i++)
        {
            var room = rooms[i == 5 ? 1 : i % 5];
            var identity = i == 5 ? 0 : i;
            var sized = identity % 5 != 4;
            var sizeCounts = Enumerable.Range(0, 10).Select(n => (Size: new[] { 64, 72, 80, 88, 100, 113, 125, 138, 150, 163 }[n], Count: n == 4 ? 0 : (identity + n) % 8)).ToList();
            var total = sizeCounts.Sum(x => x.Count);
            var q = new RoomQualityProfileViewModel
            {
                ValidSizeFruitCount = sized ? total : 0,
                ReceivingStarch = identity % 6 == 4 ? null : 2.4m + identity % 4,
                Sizes = sized ? sizeCounts.Select(x => new RoomQualitySizePoint(x.Size, x.Count * 100m / total, x.Count)).ToList() : []
            };
            var lot = new RoomLotSummaryViewModel
            {
                RoomId = room.RoomId,
                Facility = room.Facility,
                RoomCode = room.RoomCode,
                GrowerName = new[] { "Cascade Orchard", "Riverbend", "High Mesa", "Cedar Ridge", "Valley Crest", "Suncrest" }[identity % 6],
                LotCode = $"{6100 + identity}",
                CanonicalVarietyName = new[] { "Gala", "Honeycrisp", "Fuji", "Granny Smith" }[identity % 4],
                IsOrganic = identity % 3 == 1,
                CurrentBins = 60 + i * 7,
                QualityProfile = q
            };
            IReadOnlyList<RoomExportInspection> inspections = (identity % 6) switch
            {
                0 => [new(identity, 100, false, false, [new(1, "Bruising", 5), new(2, "Rot", 2), new(3, "Sunburn", 3)])],
                1 => [new(identity, 75, false, false, [new(1, "Bruising", 4), new(2, "Rot", 1)])],
                2 => [new(identity, 50, false, false, [])],
                3 => [new(identity, 10, true, true, [new(1, "Bruising", 2), new(4, "Bitter Pit", 1)])],
                4 => [],
                _ => [new(identity, 0, true, false, [])]
            };
            lots.Add(new(lot, null)
            {
                EvidenceIdentity = identity.ToString(),
                Inspections = inspections,
                Pressure = identity % 6 == 4 ? new() : new(18m + identity / 10m, 16m + identity / 10m,
                    identity == 2 ? 0 : -.8m, identity % 3 == 0 ? -1.7m : null, identity % 4 == 0 ? -2.6m : null, -2m)
            });
            room.CurrentBinsCount = (room.CurrentBinsCount ?? 0) + lot.CurrentBins;
        }
        var snapshot = new RoomDashboardExportSnapshot(DateTimeOffset.Parse("2026-12-16T06:00:00Z"), RoomExportScope.All, new(), rooms, lots);
        var bytes = RoomDashboardWorkbook.Build(snapshot);
        using var document = SpreadsheetDocument.Open(new MemoryStream(bytes), false);
        Assert.Empty(new OpenXmlValidator().Validate(document));
        var sheet = Sheet(document, "Room QC Summary");
        Assert.Equal(18 + 6, sheet.Worksheet.Descendants<Row>().Skip(8).Take(24).Count());
        using var reader = ExcelReaderFactory.CreateReader(new MemoryStream(bytes));
        var rowNumber = 0; var inventorySum = 0d; var subtotalSum = 0d;
        while (reader.Read())
        {
            rowNumber++;
            if (rowNumber < 9 || rowNumber > 32) continue;
            var count = reader.GetDouble(6);
            if (reader.GetString(2) is "ROOM TOTAL" or "EMPTY ROOM") subtotalSum += count;
            else inventorySum += count;
            if (!reader.IsDBNull(14)) Assert.Equal(reader.GetDouble(14), Enumerable.Range(15, 10).Sum(reader.GetDouble));
        }
        Assert.Equal(inventorySum, subtotalSum);
        var one = snapshot with { Scope = RoomExportScope.Room, Rooms = [rooms[1]], Lots = lots.Where(x => x.Lot.RoomId == 2).ToList() };
        if (Environment.GetEnvironmentVariable("CROPQC_EXPORT_TEST_ARTIFACTS") is { Length: > 0 } path)
        {
            Directory.CreateDirectory(path);
            File.WriteAllBytes(Path.Combine(path, "Rooms_QC_Summary_Final_Synthetic.xlsx"), bytes);
            File.WriteAllBytes(Path.Combine(path, "Individual_Room_QC_Final_Synthetic.xlsx"), RoomDashboardWorkbook.Build(one));
        }
    }
    [InventoryPostgresFact]
    public async Task Multiple_receipts_pool_evidence_once_and_shared_lot_matches_each_occupied_room()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var original = await db.Receipts.SingleAsync(x => x.Id == 100000);
        var receiving = await db.SampleTypes.FirstAsync(x => x.Name == "Receiving Sample");
        var copy = new Receipt
        {
            Id = 200000,
            CropYear = original.CropYear,
            WarehouseId = original.WarehouseId,
            RoomId = original.RoomId,
            FruitProfileId = original.FruitProfileId,
            GrowerLotId = original.GrowerLotId,
            GrowerNumber = original.GrowerNumber,
            GrowerName = original.GrowerName,
            LotCode = original.LotCode,
            BinCount = 0,
            CompuTechReceiptId = "SECOND-QC-RECEIPT",
            ReceivedAt = original.ReceivedAt,
            CreatedAt = original.CreatedAt,
            UpdatedAt = original.UpdatedAt
        };
        db.Receipts.Add(copy);
        var sample = new QcSample
        {
            ReceiptId = copy.Id,
            SampleTypeId = receiving.Id,
            SampleTakenAt = DateTimeOffset.Parse("2026-10-01T12:00:00Z"),
            CreatedAt = DateTimeOffset.UtcNow,
            Status = "Partial",
            StarchStatus = "Pending",
            PhotoStatus = "Pending",
            EmailStatus = "Not sent"
        };
        sample.FruitReadings.Add(new() { RowNumber = 1, DefectsInspected = true, SizeCategory = 64, SizeStatus = "Sized", CreatedAt = DateTimeOffset.UtcNow });
        db.QcSamples.Add(sample); await db.SaveChangesAsync();
        var service = Dashboard(db);
        var before = (await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9002, default))!;
        var lot = Assert.Single(before.Lots, x => x.Lot.GrowerLotId == 100000);
        Assert.Equal(19, lot.Lot.CurrentBins); Assert.Equal(5, lot.Lot.QualityProfile.ValidSizeFruitCount);
        Assert.Equal(1, RoomExportMath.InspectionSummary(lot.Inspections).Inspected);
        Assert.Equal(InventoryCommandStatus.Committed, (await f.Execute(await MoveCommand(db, 100000, 9001, 9002, 9001, 9003, 8))).Status);
        var inventoryBefore = await f.Snapshot();
        var all = (await service.GetRoomDashboardExportAsync(RoomExportScope.All, null, null, default))!;
        Assert.Equal(57, all.Lots.Sum(x => x.Lot.CurrentBins));
        var shared = all.Lots.Where(x => x.Lot.GrowerLotId == 100000).ToList();
        Assert.Equal(2, shared.Count); Assert.Equal(19, shared.Sum(x => x.Lot.CurrentBins));
        Assert.All(shared, x => Assert.Equal(5, x.Lot.QualityProfile.ValidSizeFruitCount));
        Assert.Equal(1, RoomExportMath.InspectionSummary(shared.SelectMany(x => x.Inspections)).Inspected);
        foreach (var item in shared)
        {
            var one = (await service.GetRoomDashboardExportAsync(RoomExportScope.Room, null, item.Lot.RoomId, default))!;
            var match = Assert.Single(one.Lots, x => x.Lot.GrowerLotId == 100000);
            Assert.Equal(item.Pressure, match.Pressure);
            Assert.Equal(JsonSerializer.Serialize(item.Inspections), JsonSerializer.Serialize(match.Inspections));
            Assert.Equal(item.Lot.CurrentBins, match.Lot.CurrentBins);
        }
        Assert.Equal(inventoryBefore, await f.Snapshot());
    }
    private static WorksheetPart Sheet(SpreadsheetDocument doc, string name) => (WorksheetPart)doc.WorkbookPart!.GetPartById(doc.WorkbookPart.Workbook.Sheets!.Elements<Sheet>().Single(x => x.Name == name).Id!);
    private static Cell Cell(WorksheetPart sheet, string address) => sheet.Worksheet.Descendants<Cell>().Single(x => x.CellReference == address);

    private sealed class SnapshotObserver(Func<Task>? duringRead = null) : DbCommandInterceptor
    {
        public bool Fired { get; private set; }
        public List<string> Commands { get; } = [];
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        { Commands.Add(command.CommandText); return ValueTask.FromResult(result); }
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            if (!Fired && duringRead is not null && command.CommandText.Contains("RoomInventoryAdjustments"))
            { Fired = true; await duringRead().WaitAsync(TimeSpan.FromSeconds(15), cancellationToken); }
            return result;
        }
    }

    internal sealed class ExportHost(string connection) : WebApplicationFactory<HomeController>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "PostgreSql",
                ["ConnectionStrings:CropQc"] = connection,
                ["Database:EnsureCreatedOnStartup"] = "false",
                ["Database:SeedMasterDataOnStartup"] = "false",
                ["Backups:Enabled"] = "false",
                ["EbsDailyBinsEmail:Enabled"] = "false",
                ["Email:Provider"] = "None"
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<CanonicalInventoryMode>(); services.AddSingleton(new CanonicalInventoryMode(true));
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
            });
        }
        public HttpClient Client(string? email, string? role = null)
        {
            var client = CreateClient(new() { AllowAutoRedirect = false, HandleCookies = true });
            if (email is not null)
            {
                var options = Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies");
                var claims = new List<Claim> { new(ClaimTypes.Email, email) };
                if (role is not null) claims.Add(new(ClaimTypes.Role, role));
                var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, "Cookies")),
                    new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(20) }, "Cookies");
                client.DefaultRequestHeaders.Add("Cookie", options.Cookie.Name + "=" + options.TicketDataFormat.Protect(ticket));
            }
            return client;
        }
    }
}
