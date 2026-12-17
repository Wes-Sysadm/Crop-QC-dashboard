using System.Net;
using System.Text.Json;
using CropQc.Data;
using CropQc.Data.Entities;
using CropQc.Data.Inventory;
using CropQc.Shared.Inventory;
using CropQc.Web.Models;
using CropQc.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static CropQc.Api.Tests.InventoryCommandTests;

namespace CropQc.Api.Tests;

public sealed class SampleReceiptCorrectionTests
{
    private const string Path = "/Receipts/3234/Edit";
    private const string Reason = "Correct the represented orchard and lot count";
    private static HttpClient Client(ReceiptLocationHttpTests.ReceiptHost host)
    {
        var client = host.CreateClient(new() { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Receipt-Test-User", "canonical-test@example.invalid");
        return client;
    }

    private static async Task Seed(Fixture f, string type = "Lot sample", string permission = "Edit",
        string facility = EmploymentFacilities.Wp, bool stock = false)
    {
        await using var db = f.CreateDbContext();
        var now = DateTimeOffset.UtcNow.AddDays(-10);
        (await db.Users.SingleAsync(x => x.Id == 8000)).EmploymentFacility = facility;
        await CanonicalOperatorSessionTests.GrantReceivingAsync(db, permission == "Edit" ? "View" : permission);
        var role = (await db.UserRoles.Include(x => x.Role).SingleAsync(x => x.UserId == 8000)).Role;
        if (permission == "Edit") role.PageAccesses.Add(new() { AreaKey = ApplicationAreas.ReceiptEdit, AccessLevel = "Create" });
        role.PageAccesses.Add(new() { AreaKey = ApplicationAreas.DailyQc, AccessLevel = "View" });
        db.GrowerLots.AddRange(new GrowerLot { Id = 200001, Grower = "BB5 ORG", LotNumber = "1451" },
            new GrowerLot { Id = 200002, Grower = "GA Orchard ORG CHIL", LotNumber = "1560" });
        var profile = await db.FruitProfiles.SingleAsync(x => x.VarietyCode == "ORPL");
        var receipt = new Receipt
        {
            Id = 3234,
            ReceiptType = type,
            CompuTechReceiptId = type == "Lot sample" ? "LS014" : "DS014",
            CropYear = 2026,
            WarehouseId = 9001,
            RoomId = 9003,
            GrowerLotId = 200001,
            GrowerName = "BB5 ORG",
            GrowerNumber = "1451",
            LotCode = "1451",
            FruitProfileId = profile.Id,
            BinCount = 32,
            ReceivedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        var sample = new QcSample
        {
            Id = 3230,
            Receipt = receipt,
            SampleTypeId = type == "Lot sample" ? 4 : 2,
            Status = "Ready to Send",
            ActualSampleSize = 25,
            StarchStatus = "Complete",
            PhotoStatus = "Complete",
            EmailStatus = "Sent",
            TakenByUserId = 8000,
            SampleTakenAt = now,
            CreatedAt = now
        };
        for (int row = 1; row <= 25; row++)
        {
            var fruit = new QcFruitReading
            {
                RowNumber = row,
                WeightGrams = 138,
                Pressure1Lbs = 18,
                Pressure2Lbs = 20,
                SizeCategory = 125,
                SizeStatus = "Sized",
                GradeId = 1,
                StarchScaleValueId = 1,
                DefectsInspected = true,
                IsCompleted = true,
                CreatedAt = now
            };
            if (row == 1) fruit.Defects.Add(new() { DefectTypeId = 1 });
            sample.FruitReadings.Add(fruit);
        }
        db.QcSamples.Add(sample);
        foreach (var name in new[] { "before.jpg", "cut.jpg", "support.pdf" })
            db.QcPhotos.Add(new()
            {
                QcSampleId = name.EndsWith(".jpg") ? 3230 : null,
                ReceiptId = name.EndsWith(".pdf") ? 3234 : null,
                FileName = name,
                FileId = name,
                SharePointDriveId = "test",
                SharePointItemId = name,
                PhotoType = "Supporting",
                PhotoSource = "Upload",
                ContentType = name.EndsWith(".pdf") ? "application/pdf" : "image/jpeg",
                FileSizeBytes = 500
            });
        db.QcSummaryEmailLogs.Add(new()
        {
            ReceiptId = 3234,
            QcSampleId = 3230,
            Status = "Sent",
            FromAddress = "from@example.invalid",
            ToAddress = "to@example.invalid",
            Subject = "Original",
            EmailBodySnapshot = "1451 / 32",
            ReportSnapshotReference = "frozen-report"
        });
        db.AuditLogs.Add(new() { Action = "Create", EntityName = "QcSample", EntityKey = "3230", CreatedAt = now, UserId = 8000 });
        await db.SaveChangesAsync();
        if (!stock) return;
        var executor = new InventoryCommandExecutor(new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection));
        foreach (var (id, count) in new[] { (200001, 32), (200002, 729) })
        {
            var result = await executor.ExecuteAsync(new(Guid.NewGuid().ToString("N"), InventoryCommandKind.ReceiveStock,
                8000, now.AddDays(-1), "Existing orchard inventory", [], Receipt: new(2026, 9001, 9003, id, profile.Id, $"TR-{id}", count)));
            Assert.True(result.Status == InventoryCommandStatus.Committed, result.Detail);
        }
    }

    [InventoryPostgresTheory]
    [InlineData("Lot sample")]
    [InlineData("Door sample")]
    public async Task Reconciled_database_allows_nonposting_receipts_and_audited_sample_saves_only(string type)
    {
        await using var f = await Fixture.Create(receiptAdmin: false);
        await Seed(f, type, "Admin");
        await using var db = f.CreateDbContext();
        await HistoricalReceiptReconciliationTests.ApplyRoomReconciliationMigration(db);
        var held = await f.Execute(await HistoricalReceiptReconciliationTests.Reconciliation(f));
        Assert.True(held.Status == InventoryCommandStatus.Committed, held.Detail);
        var dashboard = CanonicalReceivingWorkflowTests.Dashboard(db,
            new InventoryCommandExecutor(new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection)), truckReceipts: true);
        var balance = await f.Physical(9002);
        foreach (var transfer in new[] { false, true })
        {
            var created = await dashboard.CreateReceiptAsync(new()
            {
                CropYear = 2026,
                ConfirmCropYear = true,
                ReceivedAt = DateTimeOffset.UtcNow,
                CompuTechReceiptId = transfer ? "UNMATCHED" : "NEW-SAMPLE",
                WarehouseId = 9001,
                RoomId = 9002,
                FruitProfileId = 9004,
                GrowerLotId = 100000,
                BinCount = 32,
                ReceiptType = transfer ? "Truck receipt" : type,
                IsTransferReceipt = transfer
            }, default);
            Assert.Null(created.Error);
            Assert.NotNull(created.ReceiptId);
            Assert.False(await db.RoomInventoryAdjustments.AnyAsync(x => x.ReceiptId == created.ReceiptId));
        }
        Assert.Equal(balance, await f.Physical(9002));
        await using (var mixed = f.CreateDbContext())
        await using (var tx = await mixed.Database.BeginTransactionAsync())
        {
            var sample = await mixed.Receipts.SingleAsync(x => x.Id == 3234);
            sample.BinCount = 729;
            (await mixed.Receipts.SingleAsync(x => x.Id == 100000)).BinCount++;
            mixed.AuditLogs.Add(new() { Action = "CorrectSample", EntityName = "SampleReceiptCorrection", EntityKey = "mixed" });
            await Assert.ThrowsAsync<InvalidOperationException>(() => ReceiptEvidenceWriter.SaveAsync(mixed, sample, default));
            await tx.RollbackAsync();
        }
        await using var host = new ReceiptLocationHttpTests.ReceiptHost(f.Connection);
        using var client = Client(host);
        var form = ReceiptCorrectionRenderedForm.Read(await client.GetStringAsync(Path));
        ChangeLot(form);
        form["BinCount"] = "729";
        form["Reason"] = Reason;
        var ignored = new Dictionary<string, string> { ["Receipts"] = "\"Id\" <> 3234", ["AuditLogs"] = "\"EntityName\" <> 'SampleReceiptCorrection'" };
        var before = await f.Snapshot(ignored);
        await Save(client, form);
        await Save(client, form);
        Assert.Equal(before, await f.Snapshot(ignored));
        Assert.Single(await db.AuditLogs.Where(a => a.EntityName == "SampleReceiptCorrection").ToListAsync());
        Assert.Equal(729, (await db.Receipts.AsNoTracking().SingleAsync(r => r.Id == 3234)).BinCount);
        await using var oldWriter = new Npgsql.NpgsqlConnection(f.Connection);
        await oldWriter.OpenAsync();
        await using var write = new Npgsql.NpgsqlCommand("UPDATE \"Receipts\" SET \"BinCount\"=\"BinCount\" WHERE \"Id\"=3234", oldWriter);
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => write.ExecuteNonQueryAsync());
        Assert.Contains("compatible canonical writer", error.MessageText);
        var placed = await f.Execute(await HistoricalReceiptReconciliationTests.Reconciliation(f, "Place"));
        Assert.True(placed.Status == InventoryCommandStatus.Committed, placed.Detail);
    }

    private static void ChangeLot(Dictionary<string, string> form)
    {
        form["GrowerLotId"] = "200002"; form["GrowerNumber"] = "1560"; form["GrowerName"] = "GA Orchard ORG CHIL";
    }

    private static async Task Save(HttpClient client, Dictionary<string, string> form, HttpStatusCode expected = HttpStatusCode.Redirect)
    {
        using var response = await client.PostAsync(Path, new FormUrlEncodedContent(form));
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {expected}, received {response.StatusCode}. "
            + string.Join(" ", System.Text.RegularExpressions.Regex.Matches(content, "<p class=\"notice warning\">(.*?)</p>").Select(x => x.Groups[1].Value)));
    }

    [InventoryPostgresTheory]
    [InlineData("Create", EmploymentFacilities.Wp)]
    [InlineData("View", EmploymentFacilities.Wp)]
    [InlineData("Edit", EmploymentFacilities.Ebs)]
    [InlineData("Admin", EmploymentFacilities.Unassigned)]
    public async Task Sample_edit_needs_explicit_permission_and_facility(string level, string facility)
    {
        await using var f = await Fixture.Create(receiptAdmin: false);
        await Seed(f, permission: level, facility: facility);
        await using var host = new ReceiptLocationHttpTests.ReceiptHost(f.Connection);
        using var client = Client(host);
        var before = await f.Snapshot();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path)).StatusCode);
        await Save(client, new() { ["ReceiptType"] = "Lot sample" }, HttpStatusCode.Forbidden);
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task Individual_fields_and_concurrent_retry_preserve_stock_and_version()
    {
        await using var f = await Fixture.Create(receiptAdmin: false);
        await Seed(f, "Door sample");
        await using var host = new ReceiptLocationHttpTests.ReceiptHost(f.Connection);
        using var client = Client(host);
        await using var db = f.CreateDbContext();
        var before = await f.Snapshot(new Dictionary<string, string> { ["Receipts"] = "\"Id\" <> 3234", ["AuditLogs"] = "\"EntityName\" <> 'SampleReceiptCorrection'" });
        var actions = new Action<Dictionary<string, string>>[] { ChangeLot, x => x["BinCount"] = "900", x => x["RoomId"] = "9002", x => x["FruitProfileId"] = "9004" };
        foreach (var change in actions)
        {
            var form = ReceiptCorrectionRenderedForm.Read(await client.GetStringAsync(Path));
            change(form);
            form["Reason"] = Reason;
            await Task.WhenAll(Save(client, form), Save(client, form));
        }
        var row = await db.Receipts.SingleAsync(x => x.Id == 3234);
        Assert.Equal(4L, row.ConcurrencyVersion);
        Assert.Equal(4, await db.AuditLogs.CountAsync(x => x.EntityName == "SampleReceiptCorrection"));
        Assert.Equal("1560", row.LotCode);
        Assert.Equal(900, row.BinCount);
        Assert.Equal(9002, row.RoomId);
        Assert.Equal(9004, row.FruitProfileId);
        Assert.Equal(before, await f.Snapshot(new Dictionary<string, string> { ["Receipts"] = "\"Id\" <> 3234", ["AuditLogs"] = "\"EntityName\" <> 'SampleReceiptCorrection'" }));
    }

    [InventoryPostgresFact]
    public async Task Deny_forgery_conflicting_origin_bad_master_and_atomic_audit_failure()
    {
        await using var f = await Fixture.Create(receiptAdmin: false);
        await Seed(f);
        await using var host = new ReceiptLocationHttpTests.ReceiptHost(f.Connection);
        using var client = Client(host);
        await using var db = f.CreateDbContext();
        var form = ReceiptCorrectionRenderedForm.Read(await client.GetStringAsync(Path));
        form["Reason"] = Reason;
        form["BinCount"] = "729";
        var before = await f.Snapshot();
        foreach (var (field, value) in new Dictionary<string, string>
        {
            ["Reason"] = " ",
            ["ReceiptType"] = "Truck receipt",
            ["GrowerLotId"] = "200002",
            ["GrowerName"] = "wrong",
            ["BinCount"] = "-1",
            ["RoomId"] = "1",
            ["WarehouseId"] = "4",
            ["CropYear"] = "2025",
            ["FruitProfileId"] = "999999",
            ["CompuTechReceiptId"] = "LS015",
            ["OperationKey"] = "",
            ["AdditionalStockTarget"] = "9002|fake",
            ["IsTransferReceipt"] = "true"
        }) await Save(client, new(form) { [field] = value }, HttpStatusCode.BadRequest);
        foreach (var route in new[] { "Edit", "AdminInventoryOverride" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/Receipts/100000/" + route, new FormUrlEncodedContent(form))).StatusCode);
        Assert.Equal(before, await f.Snapshot());
        // A deferred failure would escape SaveChanges. Force an audit insertion failure inside the unit of work.
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"AuditLogs\" ADD CONSTRAINT fail_sample CHECK (\"Action\" <> 'CorrectSample')");
        await Save(client, form, HttpStatusCode.BadRequest);
        Assert.Equal(before, await f.Snapshot());
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"AuditLogs\" DROP CONSTRAINT fail_sample");
        var existing = await db.RoomInventoryAdjustments.FirstAsync(x => x.ReceiptId == 100000);
        existing.ReceiptId = 3234;
        await db.SaveChangesAsync();
        before = await f.Snapshot();
        using var blocked = await client.PostAsync(Path, new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Contains("inventory or custody records", await blocked.Content.ReadAsStringAsync());
        Assert.Equal(before, await f.Snapshot());
    }

    [Fact]
    public void Persisted_sample_dispatch_precedes_inventory_and_has_no_physical_writer()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(System.IO.Path.Combine(root.FullName, "CropQc.sln"))) root = root.Parent;
        string Source(string name) => File.ReadAllText(System.IO.Path.Combine(root!.FullName, "src", "CropQc.Web", "Services", name + ".cs"));
        var router = Source("ReceiptEditService");
        var route = router.IndexOf("SampleReceiptCorrection.IsSample(saved.ReceiptType)", StringComparison.Ordinal);
        Assert.True(route > 0 && route < router.IndexOf("CanonicalApplicationReplay", StringComparison.Ordinal));
        Assert.Contains("return await samples.SaveAsync", router);
        var sample = Source("SampleReceiptCorrection");
        Assert.Contains("!IsSample(receipt.ReceiptType)", sample);
        Assert.Contains("HasPhysicalEvidenceAsync(receipt.Id", sample);
        Assert.DoesNotContain("IInventoryCommandExecutor", sample);
        Assert.DoesNotContain("ApplyEditAsync", sample);
        Assert.DoesNotContain("CanonicalCommandTransaction", sample);
    }

    [InventoryPostgresTheory]
    [InlineData("Lot sample", "Edit")]
    [InlineData("Door sample", "Admin")]
    public async Task One_save_preserves_every_physical_row_and_reassigns_live_QC_once(string type, string permission)
    {
        await using var f = await Fixture.Create(receiptAdmin: false);
        await Seed(f, type, permission, stock: true);
        await using var host = new ReceiptLocationHttpTests.ReceiptHost(f.Connection);
        using var client = Client(host);
        await using var db = f.CreateDbContext();
        var original = await db.Receipts.AsNoTracking().SingleAsync(x => x.Id == 3234);
        var conservation = new InventoryConservationReportService(db, new CropQc.Web.Services.RoomInventoryLedgerQueryService(db), 2026);
        var totals = await conservation.ReconcileReceiptsAsync(default);
        Assert.DoesNotContain(totals.Receipts, x => x.ReceiptId == 3234);
        Assert.Equal(761, await f.Physical(9003));
        var ignored = new Dictionary<string, string> { ["Receipts"] = "\"Id\" <> 3234", ["AuditLogs"] = "\"EntityName\" <> 'SampleReceiptCorrection'" };
        var detail = await client.GetStringAsync("/Receipts/3234");
        Assert.Contains("/Receipts/3234/Edit", detail);
        Assert.Contains("<strong>32</strong><span>Represented bins</span>", detail);
        Assert.DoesNotContain("Received bins", detail);
        Assert.DoesNotContain("Current packable inventory", detail);
        var before = await f.Snapshot(ignored);
        await CheckReports(200001, 200002, 32);
        var page = await client.GetStringAsync(Path);
        Assert.Contains("Represented bins", page);
        Assert.DoesNotContain("ExpectedInventoryStateToken", page);
        Assert.DoesNotContain("TrueUpAllocations", page);
        var form = ReceiptCorrectionRenderedForm.Read(page);
        await Save(client, new(form) { ["ReceiptType"] = "Truck receipt", ["Reason"] = Reason }, HttpStatusCode.BadRequest);
        ChangeLot(form); form["BinCount"] = "729"; form["Reason"] = Reason;
        await Save(client, form);
        var after = await db.Receipts.AsNoTracking().SingleAsync(x => x.Id == 3234);
        Assert.Equal((200002, "1560", "1560", "GA Orchard ORG CHIL", 729, 1L),
            (after.GrowerLotId, after.LotCode, after.GrowerNumber, after.GrowerName, after.BinCount, after.ConcurrencyVersion));
        Assert.Equal((original.ReceivedAt, original.CompuTechReceiptId, original.ReceiptType, original.CreatedAt),
            (after.ReceivedAt, after.CompuTechReceiptId, after.ReceiptType, after.CreatedAt));
        var audit = await db.AuditLogs.SingleAsync(x => x.EntityName == "SampleReceiptCorrection");
        Assert.Equal(8000, audit.UserId);
        Assert.Equal(after.UpdatedAt, audit.CreatedAt);
        Assert.Contains("1451", audit.BeforeValuesJson);
        Assert.Contains("1560", audit.AfterValuesJson);
        Assert.Contains(Reason, audit.AfterValuesJson);
        Assert.Contains("3230", audit.AfterValuesJson);
        await CheckReports(200002, 200001, 729);
        var correctedDetail = await client.GetStringAsync("/Receipts/3234");
        Assert.Contains("<strong>729</strong><span>Represented bins</span>", correctedDetail);
        Assert.DoesNotContain("Current packable inventory", correctedDetail);
        Assert.Equal(before, await f.Snapshot(ignored));
        Assert.Equal(JsonSerializer.Serialize(totals.Receipts.OrderBy(x => x.ReceiptId)),
            JsonSerializer.Serialize((await conservation.ReconcileReceiptsAsync(default)).Receipts.OrderBy(x => x.ReceiptId)));
        var saved = await f.Snapshot();
        await Save(client, form);
        await Save(client, new(form) { ["Reason"] = "different intent" }, HttpStatusCode.Conflict);
        await Save(client, new(form) { ["OperationKey"] = Guid.NewGuid().ToString("N") }, HttpStatusCode.Conflict);
        Assert.Equal(saved, await f.Snapshot());

        async Task CheckReports(int active, int previous, int bins)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var dashboard = scope.ServiceProvider.GetRequiredService<IDashboardDataService>();
            var detail = await dashboard.GetReceiptDetailAsync(3234, default);
            Assert.Equal(bins, detail.Receipt!.BinCount);
            Assert.Single(detail.Samples);
            var qc = await dashboard.GetSampleDetailAsync(3230, default);
            Assert.Equal(active == 200002 ? "1560" : "1451", qc.Receipt!.GrowerNumber);
            Assert.Equal(25, qc.FruitRows.Count);
            var export = (await dashboard.GetRoomDashboardExportAsync(RoomExportScope.Room, null, 9003, default))!;
            var current = Assert.Single(export.Lots, x => x.Lot.GrowerLotId == active);
            var former = Assert.Single(export.Lots, x => x.Lot.GrowerLotId == previous);
            Assert.Equal(761, export.Lots.Sum(x => x.Lot.CurrentBins));
            Assert.Equal(0, former.Lot.QualityProfile.ValidSizeFruitCount);
            Assert.Equal(25, current.Lot.QualityProfile.ValidSizeFruitCount);
            Assert.All(qc.FruitRows, row => Assert.Equal(1, row.StarchScaleValueId));
            // Only Receiving Samples establish baseline starch, even with 25 recorded readings.
            Assert.Equal(0, current.Lot.QualityProfile.StarchReadingCount);
            Assert.Null(current.Lot.QualityProfile.ReceivingStarch);
            Assert.Equal(bins, current.Lot.QualityProfile.SizeRepresentedBins);
            Assert.Equal(19m, current.Pressure.Current);
            Assert.DoesNotContain(export.Lots.SelectMany(x => x.Lot.ReceiptEvidence), x => x.ReceiptId == 3234);
            var inspection = Assert.Single(current.Inspections, x => x.SampleId == 3230);
            Assert.Equal(25, inspection.Inspected);
            Assert.Equal(1, Assert.Single(inspection.Defects).Count);
            var home = await dashboard.GetHomeDashboardAsync(new() { RoomStatus = "All" }, default);
            Assert.Equal(761, home.RoomSummaries.Single(x => x.RoomId == 9003).CurrentBinsCount);
            var linked = await db.QcSamples.AsNoTracking().AsSplitQuery().Include(x => x.SampleType)
                .Include(x => x.Receipt).ThenInclude(x => x!.FruitProfile)
                .Include(x => x.Receipt).ThenInclude(x => x!.Warehouse)
                .Include(x => x.Receipt).ThenInclude(x => x!.Room)
                .Include(x => x.FruitReadings).ThenInclude(x => x.Grade)
                .Include(x => x.FruitReadings).ThenInclude(x => x.StarchScaleValue)
                .Include(x => x.FruitReadings).ThenInclude(x => x.Defects).ThenInclude(x => x.DefectType)
                .SingleAsync(x => x.Id == 3230);
            // Compose in memory with no loaded storage keys. No delivery or external photo access.
            var preview = await scope.ServiceProvider.GetRequiredService<IQcSummaryEmailComposer>()
                .ComposeAsync(linked, qc.Readiness, null, false, null, default);
            Assert.Contains($"Represented bins: {bins}", preview.TextBody);
            Assert.Contains(linked.Receipt!.GrowerName, preview.HtmlBody);
            Assert.Contains(linked.Receipt.LotCode, preview.Subject);
            using var workbook = new MemoryStream(await new ReceivingExportService(db).ExportReceivingDataAsync(default));
            using var archive = new System.IO.Compression.ZipArchive(workbook);
            using var sheet = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
            var xml = System.Xml.Linq.XDocument.Load(sheet);
            var rows = xml.Descendants(xml.Root!.Name.Namespace + "row")
                .Select(row => row.Elements().Select(cell => cell.Value).ToArray())
                .Where(row => row[0] == original.CompuTechReceiptId).ToArray();
            Assert.Equal(25, rows.Length);
            Assert.All(rows, row =>
            {
                Assert.Equal(linked.Receipt.GrowerName, row[6]);
                Assert.Equal(linked.Receipt.LotCode, row[7]);
                Assert.Equal(bins.ToString(), row[11]);
            });
            var sizes = await new QcEmailSizeSnapshotService(db).CaptureAsync(linked, default);
            Assert.Equal(25, sizes.EntireLot.Counts.Sum(x => x.Count) + sizes.EntireLot.UnclassifiedCount);
        }
    }
}
