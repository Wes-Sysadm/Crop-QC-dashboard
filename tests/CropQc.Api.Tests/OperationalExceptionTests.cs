using System.Text.Json;
using CropQc.Data;
using CropQc.Data.Entities;
using CropQc.Data.Exceptions;
using CropQc.Data.Inventory;
using CropQc.Shared.Inventory;
using CropQc.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using static CropQc.Api.Tests.InventoryCommandTests;

namespace CropQc.Api.Tests;

public sealed class OperationalExceptionTests
{
    private static Task<InventoryAvailabilityBatch> Preview(CropQcDbContext db, params int[] rooms) =>
        new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db)).ResolveAsync(
            new(9001, [.. rooms]) { VerifyOrigins = true }, new() { IncludePacking = true, AllowIndependentCohorts = true }, DateTimeOffset.UtcNow);

    [InventoryPostgresFact]
    public async Task Audited_increase_after_independently_funded_transfer_preserves_aggregate_and_history()
    {
        await using var f = await Fixture.Create();
        await using var db = f.CreateDbContext();
        await History(db);
        var before = await f.Snapshot();
        var preview = await Preview(db, 9002, 9003);
        var source = preview.Positions.Single(x => x.Location.RoomId == 9002);
        Assert.True(source.IsOperable, string.Join(",", source.Blockers));
        Assert.Equal(49, source.AvailableQuantity);
        var destination = preview.Positions.Single(x => x.Location.RoomId == 9003);
        Assert.Equal(51, destination.AuthoritativeQuantity);
        Assert.DoesNotContain(destination.Blockers, b => b.Code == InventoryBlockerCode.UnverifiedOrigin);
        Assert.Equal(before, await f.Snapshot());
        var command = await f.Command(InventoryCommandKind.Dump, 1);
        var result = await f.Execute(command);
        Assert.True(result.Status == InventoryCommandStatus.Committed, result.Detail);
        Assert.Equal(48, await f.Physical());
        Assert.Equal(51, await f.Physical(9003));
        Assert.Equal(16, (await db.Receipts.AsNoTracking().SingleAsync(x => x.Id == 100000)).BinCount);
        Assert.Equal(new[] { 12, 4 }, await db.RoomInventoryAdjustments.Where(x => x.ReceiptId == 100000)
            .OrderBy(x => x.Id).Select(x => x.ChangeAmount).ToArrayAsync());
        Assert.Single(await db.AuditLogs.Where(x => x.EntityName == nameof(Receipt)).ToListAsync());
    }

    [InventoryPostgresTheory]
    [InlineData("unfunded")]
    [InlineData("same-receipt")]
    [InlineData("missing-audit")]
    [InlineData("unbalanced")]
    [InlineData("reversed")]
    [InlineData("wrong-room")]
    public async Task Unsupported_revision_blocks_before_selection_and_at_commit_without_hiding_other_lots(string defect)
    {
        await using var f = await Fixture.Create(2);
        await using var db = f.CreateDbContext();
        await History(db, defect);
        var before = await f.Snapshot();
        var preview = await Preview(db, 9002, 9003);
        var held = preview.Positions.Single(x => x.Location.RoomId == 9002 && x.Identity.GrowerLotId == 100000);
        Assert.Equal(0, held.AvailableQuantity);
        Assert.Contains("bins on hold", CanonicalInventoryMessages.Blocker(held));
        Assert.Contains("ReceiptRevisionUnverified", CanonicalInventoryMessages.Blocker(held));
        Assert.Contains(preview.Positions.Single(x => x.Location.RoomId == 9003).Blockers, x => x.Code == InventoryBlockerCode.UnverifiedOrigin);
        Assert.True(preview.Positions.Single(x => x.Identity.GrowerLotId == 100001).IsOperable);
        var result = await f.Execute(new(Guid.NewGuid().ToString("N"), InventoryCommandKind.Dump, 8000, DateTimeOffset.UtcNow,
            "Synthetic source proof", [new(new(held.Identity, held.Location, held.Watermark.Fingerprint, []), 1, "u")]));
        Assert.Equal(InventoryCommandStatus.Blocked, result.Status);
        Assert.Contains("proven revision", result.Detail);
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task Rejection_is_recorded_after_rollback_without_changing_the_original_outcome()
    {
        await using var f = await Fixture.Create();
        await using var db = f.CreateDbContext();
        await History(db, "missing-audit");
        var command = await f.Command(InventoryCommandKind.Dump, 1);
        var filters = new Dictionary<string, string> { ["OperationalExceptions"] = "false", ["ExceptionEvents"] = "false", ["ExceptionLinks"] = "false" };
        var before = await f.Snapshot(filters);
        var normal = await f.Execute(command);
        Assert.True(normal.Status == InventoryCommandStatus.Blocked && normal.Detail!.Contains("proven revision"), normal.Detail);
        Assert.Empty(await db.Set<OperationalException>().ToArrayAsync());
        foreach (var recorder in new IExceptionRecorder[] { new Broken(), new ExceptionRecorder(f), new ExceptionRecorder(f) })
        {
            var result = await new InventoryCommandExecutor(f, exceptions: recorder).ExecuteAsync(command);
            Assert.Equal(normal.Status, result.Status);
            Assert.Equal(normal.Detail, result.Detail);
        }
        var parent = await db.Set<OperationalException>().SingleAsync();
        Assert.Equal("ReceiptRevisionUnverified", parent.Code);
        Assert.Equal(1, parent.Occurrences);
        Assert.Equal(2, await db.Set<ExceptionEvent>().CountAsync());
        Assert.Equal(new[] { "Ledger", "Ledger", "Receipt", "Room" }, await db.Set<ExceptionLink>().OrderBy(x => x.Kind).Select(x => x.Kind).ToArrayAsync());
        Assert.DoesNotContain("100000", CanonicalInventoryMessages.Result(normal));
        Assert.Contains("ReceiptRevisionUnverified", CanonicalInventoryMessages.Result(normal));
        Assert.Equal(before, await f.Snapshot(filters));
    }

    [InventoryPostgresFact]
    public async Task Actual_run_shows_the_held_balance_and_keeps_other_lots_selectable()
    {
        await using var f = await Fixture.Create(2);
        await using var db = f.CreateDbContext();
        await History(db, "missing-audit");
        var before = await f.Snapshot();
        var factory = new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection);
        await using var web = factory.CreateDbContext();
        var service = new BinsRunService(web, new CanonicalOutsideWorkflowTests.Access(),
            NullLogger<BinsRunService>.Instance, canonicalCommands: new InventoryCommandExecutor(factory));
        var page = await service.GetPageAsync(new() { Section = "Actual", WarehouseId = 9001, RoomIds = [9002] },
            CanonicalReceivingWorkflowTests.Operator().HttpContext!.User, default);
        var held = Assert.Single(page.AvailableInventory, x => x.GrowerLotId == 100000);
        Assert.False(held.IsAvailable);
        Assert.Equal(49, held.CurrentBins);
        Assert.Contains("49 bins on hold", held.UnavailableReason);
        Assert.Contains("administrator", held.UnavailableReason);
        Assert.True(Assert.Single(page.AvailableInventory, x => x.GrowerLotId == 100001).IsAvailable);
        Assert.Equal(before, await f.Snapshot());
    }

    private sealed class Broken : IExceptionRecorder
    {
        public Task<Guid> RecordAsync(ExceptionObservation observation, CancellationToken ct) => throw new TimeoutException();
    }

    [InventoryPostgresFact]
    public async Task Migration_and_concurrent_discovery_group_only_proven_causes_once()
    {
        await using var f = await Fixture.Create();
        await using var db = f.CreateDbContext();
        var before = await f.Snapshot();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"ExceptionLinks\", \"ExceptionEvents\", \"OperationalExceptions\"");
        var migration = new CropQc.Data.Migrations.OperationalExceptions { ActiveProvider = "Npgsql.EntityFrameworkCore.PostgreSQL" };
        foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations, db.Model))
            await db.Database.ExecuteSqlRawAsync(command.CommandText);
        Assert.Equal(before, await f.Snapshot());
        var sample = new ExceptionObservation("Inventory", "Origin", "Blocking", 9001, "Ledger:1", "attempt",
            "Missing record", "Cannot pack", "Inspect records", [new("Room", "1", 9001)], JsonSerializer.SerializeToElement(new { Quantity = 12 }));
        var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => new ExceptionRecorder(f).RecordAsync(sample with
        {
            DetectionKey = $"attempt-{i % 2}",
            Records = [.. sample.Records, new("Receipt", (i % 2).ToString(), 9001)]
        }, default)));
        var id = Assert.Single(ids.Distinct());
        var recorder = new ExceptionRecorder(f);
        Assert.NotEqual(id, await recorder.RecordAsync(sample with { ProvenCauseKey = "Ledger:2" }, default));
        Assert.NotEqual(id, await recorder.RecordAsync(sample with { WarehouseId = 9006, Records = [new("Room", "2", 9006)] }, default));
        var parent = await db.Set<OperationalException>().SingleAsync(x => x.Id == id);
        Assert.Equal(2, parent.Occurrences);
        Assert.True(parent.FirstSeen <= parent.LastSeen);
        Assert.Equal(3, await db.Set<ExceptionLink>().CountAsync(x => x.ExceptionId == id));
        Assert.Single(await db.Set<ExceptionEvent>().Where(x => x.ExceptionId == id && x.Kind == "DiscoveryQueued").ToArrayAsync());
        Assert.Equal(2, await db.Set<ExceptionEvent>().CountAsync(x => x.ExceptionId == id && x.Kind == "Detected"));
        Assert.Throws<InvalidOperationException>(() => migration.DownOperations);
    }

    private static async Task History(CropQcDbContext db, string defect = "")
    {
        var at = InventoryEvidenceCorpus.Start;
        var receipt = await db.Receipts.SingleAsync(r => r.Id == 100000);
        var origin = await db.RoomInventoryAdjustments.SingleAsync(r => r.Id == receipt.Id);
        origin.ChangeAmount = origin.NewBinCount = 12;
        receipt.BinCount = 16;
        receipt.ConcurrencyVersion = 1;
        receipt.UpdatedAt = at.AddMinutes(8);
        var other = defect == "unfunded" ? 5 : 40;
        foreach (var (id, bins) in new[] { (200000, 44), (200001, other) })
        {
            var arrival = (Receipt)db.Entry(receipt).CurrentValues.ToObject();
            arrival.Id = id;
            arrival.BinCount = bins;
            arrival.CompuTechReceiptId = $"Synthetic-{id}";
            arrival.ReceivedAt = arrival.CreatedAt = arrival.UpdatedAt = at.AddMinutes(-1);
            var row = (RoomInventoryAdjustment)db.Entry(origin).CurrentValues.ToObject();
            row.Id = id;
            row.ReceiptId = id;
            row.ChangeAmount = row.NewBinCount = bins;
            row.CreatedAt = row.AdjustmentAt = arrival.ReceivedAt;
            db.AddRange(arrival, row);
        }
        var transfer = new RoomTransfer
        {
            Id = 700,
            OperationKey = "test-transfer",
            SourceWarehouseId = 9001,
            SourceRoomId = 9002,
            DestinationWarehouseId = 9001,
            DestinationRoomId = defect == "wrong-room" ? 9002 : 9003,
            CropYear = receipt.CropYear,
            GrowerLotId = receipt.GrowerLotId,
            FruitProfileId = receipt.FruitProfileId,
            GrowerName = "Corpus",
            LotNumber = receipt.LotCode,
            BinCount = 51,
            Reason = "Synthetic transfer",
            TransferredAt = at.AddMinutes(1),
            CreatedAt = at.AddMinutes(1),
            IsReversed = defect == "reversed"
        };
        db.Add(transfer);
        foreach (var outgoing in new[] { true, false })
        {
            var row = (RoomInventoryAdjustment)db.Entry(origin).CurrentValues.ToObject();
            row.Id = outgoing ? 300000 : 300001;
            row.ReceiptId = defect == "same-receipt" ? receipt.Id : 200000;
            row.AdjustmentType = outgoing ? "TransferOut" : "TransferIn";
            row.RoomTransferId = transfer.Id;
            row.RoomId = outgoing ? 9002 : 9003;
            row.OldBinCount = outgoing ? 56 + other : 0;
            row.ChangeAmount = outgoing ? -51 : defect == "unbalanced" ? 50 : 51;
            row.NewBinCount = row.OldBinCount.Value + row.ChangeAmount;
            row.AdjustmentAt = transfer.TransferredAt;
            row.CreatedAt = transfer.CreatedAt.AddSeconds(outgoing ? 1 : 2);
            row.InventoryInvariantVersion = 1;
            row.InventoryOperationKey = $"test-leg-{row.Id}";
            db.Add(row);
        }
        var edit = (RoomInventoryAdjustment)db.Entry(origin).CurrentValues.ToObject();
        edit.Id = 400000;
        edit.AdjustmentType = "ReceiptEdit";
        edit.OldBinCount = 12;
        edit.ChangeAmount = 4;
        edit.NewBinCount = 16;
        edit.CreatedByUserId = 8000;
        edit.Reason = "Receipt source adjustment";
        edit.AdjustmentAt = receipt.UpdatedAt.AddMilliseconds(1);
        edit.CreatedAt = receipt.UpdatedAt.AddMilliseconds(2);
        db.Add(edit);
        string Snapshot(int bins) => JsonSerializer.Serialize(new
        {
            receipt.CropYear,
            receipt.ReceivedAt,
            receipt.CompuTechReceiptId,
            receipt.ReceiptType,
            receipt.WarehouseId,
            receipt.RoomId,
            receipt.FruitProfileId,
            receipt.GrowerLotId,
            receipt.GrowerNumber,
            receipt.GrowerName,
            receipt.LotCode,
            BinCount = bins
        });
        if (defect != "missing-audit")
            db.AuditLogs.Add(new()
            {
                EntityName = nameof(Receipt),
                EntityKey = receipt.Id.ToString(),
                Action = "Update",
                UserId = 8000,
                SourceApplication = "Web",
                CreatedAt = edit.CreatedAt.AddMilliseconds(1),
                BeforeValuesJson = Snapshot(12),
                AfterValuesJson = Snapshot(16)
            });
        (await db.TreatmentLineageSegments.SingleAsync(x => x.Id == 100000)).CurrentBins = 9 + other;
        await db.SaveChangesAsync();
    }
}
