using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Xml.Linq;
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
        Assert.Contains("No rooms match", Sheet(workbook, "Room Summary").Worksheet.InnerText);
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task Single_room_workbook_reuses_profiles_and_has_numeric_cells_native_charts_and_valid_references()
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
        Assert.Equal(new[] { "Room Summary", "Grower-Lot Details", "Size Distributions", "Receiving Starch" }, document.WorkbookPart!.Workbook.Sheets!.Elements<Sheet>().Select(x => x.Name!.Value));
        Assert.Empty(new OpenXmlValidator().Validate(document).Select(x => x.Description + " " + x.Path?.XPath));
        Assert.Empty(document.WorkbookPart.ExternalWorkbookParts);
        var summary = Sheet(document, "Room Summary");
        Assert.Equal("57", Cell(summary, "I7").CellValue!.Text);
        Assert.Equal(CellValues.Number, Cell(summary, "I7").DataType!.Value);
        Assert.Equal(5u, Cell(summary, "T7").StyleIndex!.Value);
        Assert.Equal(6d, summary.Worksheet.Descendants<Pane>().Single().VerticalSplit!.Value);
        Assert.NotNull(summary.Worksheet.GetFirstChild<AutoFilter>());
        var sizes = Sheet(document, "Size Distributions");
        Assert.Equal(new[] { "80", "88", "100", "113", "125" }, sizes.Worksheet.Descendants<Row>().Skip(6).Take(5).Select(x => x.Elements<Cell>().ElementAt(7).CellValue!.Text));
        Assert.Equal("0", Cell(sizes, "I8").CellValue!.Text);
        Assert.Equal("0.625", Cell(sizes, "I7").CellValue!.Text);
        Assert.Equal("38", Cell(sizes, "L7").CellValue!.Text);
        Assert.Equal("19", Cell(sizes, "M7").CellValue!.Text);
        Assert.Equal(3, sizes.DrawingsPart!.ChartParts.Count());
        foreach (var chart in sizes.DrawingsPart.ChartParts)
        {
            var xml = XDocument.Load(chart.GetStream());
            XNamespace c = "http://schemas.openxmlformats.org/drawingml/2006/chart";
            foreach (var reference in xml.Descendants(c + "numRef"))
            {
                var formula = reference.Element(c + "f")!.Value;
                Assert.StartsWith("'Size Distributions'!$", formula);
                var start = formula.Split('!')[1].Split(':')[0].Replace("$", "");
                var cached = reference.Descendants(c + "pt").First().Element(c + "v")!.Value;
                Assert.Equal(Cell(sizes, start).CellValue!.Text, cached);
            }
        }
        using var reader = ExcelReaderFactory.CreateReader(new MemoryStream(bytes));
        var sheets = 0;
        do { sheets++; while (reader.Read()) { } } while (reader.NextResult());
        Assert.Equal(4, sheets);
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
        Assert.Null(Sheet(document, "Size Distributions").DrawingsPart);
        Assert.Contains("No sample data", Sheet(document, "Size Distributions").Worksheet.InnerText);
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
            Assert.Equal(4, workbook.WorkbookPart!.Workbook.Sheets!.ChildElements.Count);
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
        Assert.Equal(CellValues.InlineString, Cell(Sheet(workbook, "Room Summary"), "D7").DataType!.Value);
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
