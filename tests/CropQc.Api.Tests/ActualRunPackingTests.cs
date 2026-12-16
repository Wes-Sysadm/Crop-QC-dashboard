using System.Text.Json;
using CropQc.Data;
using CropQc.Data.Entities;
using CropQc.Data.Inventory;
using CropQc.Shared.Inventory;
using CropQc.Web.Models;
using CropQc.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static CropQc.Api.Tests.InventoryCommandTests;

namespace CropQc.Api.Tests;

public sealed class ActualRunPackingTests
{
    private const int Room = 9002, Other = 9003, A = 50001, B = 50002, C = 50003;
    private static readonly DateTimeOffset Start = InventoryEvidenceCorpus.Start;
    private static string Lot(int id) => $"PACK-{id}";
    private static string Key(int id) => new InventoryIdentity(2026, id, 9004, Lot(id), Lot(id), "CGAL", "Conventional", false, "").Key;

    [InventoryPostgresFact]
    public async Task Three_lots_pack_atomically_edit_override_and_restore_exact_placements()
    {
        await using var f = await Fixture.Create(0);
        await using (var seed = f.CreateDbContext()) await Seed(seed);
        var factory = new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection);
        await using var db = factory.CreateDbContext();
        var principal = CanonicalReceivingWorkflowTests.Operator().HttpContext!.User;
        BinsRunService Service(IInventoryCommandObserver? observer = null) => new(db, new CanonicalOutsideWorkflowTests.Access(),
            NullLogger<BinsRunService>.Instance, canonicalCommands: new InventoryCommandExecutor(factory, observer, new CanonicalRunExpectationWriter()));
        var service = Service();
        async Task<InventoryAvailabilityResult[]> Read() => (await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db))
            .ResolveAsync(new(9001, [Room]), new() { IncludePacking = true, AllowIndependentCohorts = true }, DateTimeOffset.UtcNow))
            .Positions.Where(p => p.Identity.IsComplete).OrderBy(p => p.Identity.GrowerLotId).ToArray();
        var initial = await Read();
        Assert.Equal([55, 275, 184], initial.Select(p => p.AvailableQuantity).ToArray());
        Assert.Equal(514, initial.Sum(p => p.AuthoritativeQuantity));
        Assert.All(initial, p => Assert.NotEqual(InventoryConfidence.Proven, p.ReceiptProvenance.Confidence));
        Assert.Equal(6, initial[1].TreatmentSlices.Length);
        Assert.Equal(4, initial[1].Placements.Count(p => p.Signature == "u"));
        var page = await service.GetPageAsync(new() { Section = "Actual", WarehouseId = 9001, RoomIds = [Room] }, principal, default);
        ActualRunLineForm Line(int id, int bins)
        {
            var option = page.AvailableInventory.First(x => x.GrowerLotId == id);
            return new() { InventoryKey = option.InventoryKey, BinsRun = bins, PackingMode = "Automatic", CanonicalFingerprint = option.CanonicalFingerprint };
        }
        var form = new ActualRunForm
        {
            RunFacilityWarehouseId = 9001,
            RunAt = Start.AddMonths(2),
            SalesDeskId = await db.SalesDesks.Where(x => x.IsActive).Select(x => x.Id).FirstAsync(),
            Lines = [Line(A, 55), Line(B, 274), Line(C, 61)]
        };
        var before = await f.Snapshot();
        var mixed = form.Lines[1];
        mixed.BinsRun = 276;
        Assert.Contains("275", await service.CreateActualRunAsync(form, principal, default));
        mixed.BinsRun = 274;
        mixed.PackingMode = "Manual";
        mixed.Allocation = new() { ["u"] = 274 };
        Assert.Contains("mismatch", await service.CreateActualRunAsync(form, principal, default));
        mixed.Allocation = new() { ["u"] = 176 };
        Assert.Contains("mismatch", await service.CreateActualRunAsync(form, principal, default));
        mixed.PackingMode = "Automatic"; mixed.Allocation = null;
        await Assert.ThrowsAsync<IOException>(() => Service(new Observer((stage, _) => stage == "PersistedSource7"
            ? Task.FromException(new IOException("rollback")) : Task.CompletedTask)).CreateActualRunAsync(form, principal, default));
        Assert.Equal(before, await f.Snapshot());
        Assert.Null(await service.CreateActualRunAsync(form, principal, default));
        var after = await Read();
        Assert.Equal([0, 1, 123], after.Select(p => p.AuthoritativeQuantity).ToArray());
        Assert.Equal(124, after.Sum(p => p.AvailableQuantity));
        var ledger = new CropQc.Web.Services.RoomInventoryLedgerQueryService(db);
        var readiness = await new TreatmentLineageReadinessService(ledger, db).VerifyAsync(default);
        Assert.True(readiness.Success, readiness.Message);
        var committed = await new InventoryConservationReportService(db, ledger, 2026).AnalyzeAsync(default);
        Assert.True(committed.IsReady, JsonSerializer.Serialize(committed));
        Assert.Equal("u", Assert.Single(after[1].TreatmentSlices).Signature);
        Assert.True(after[1].HasAccountingAllocation);
        Assert.Equal(Start.AddHours(6), Assert.Single(after[1].Placements).First);
        Assert.Equal(124, await db.TreatmentLineageSegments.Where(s => s.RoomId == Room).SumAsync(s => s.CurrentBins));
        var consumed = await db.BinsRunEntries.AsNoTracking().ToArrayAsync();
        Assert.Equal(8, consumed.Length);
        Assert.Equal(390, consumed.Sum(e => e.BinsRun));
        Assert.Equal(176, consumed.Single(e => e.GrowerLotId == B && e.TreatmentSignatureSnapshot == "u").BinsRun);
        Assert.All(consumed, e => Assert.Contains("Automatic LIFO · accounting", e.TreatmentSummarySnapshot));
        Assert.Equal(8, await db.AuditLogs.CountAsync(a => a.Action == "ActualRunPacking"));
        var saved = await f.Snapshot();
        Assert.Null(await service.CreateActualRunAsync(form, principal, default));
        form.Lines[2].BinsRun++;
        Assert.NotNull(await service.CreateActualRunAsync(form, principal, default));
        form.OperationKey = Guid.NewGuid().ToString("N");
        Assert.NotNull(await service.CreateActualRunAsync(form, principal, default));
        Assert.Equal(saved, await f.Snapshot());
        var run = await db.ActualRuns.AsNoTracking().SingleAsync();
        page = await service.GetPageAsync(new() { Section = "Actual", EditActualRunId = run.Id, WarehouseId = 9001, RoomIds = [Room] }, principal, default);
        Assert.Equal(514, page.AvailableInventory.Where(x => x.IsAvailable).Sum(x => x.CurrentBins));
        form.Id = run.Id; form.ConcurrencyVersion = run.ConcurrencyVersion; form.CorrectionReason = "Known split";
        form.Lines = [Line(A, 55), Line(B, 274), Line(C, 61)];
        mixed = form.Lines[1];
        mixed.PackingMode = "Manual";
        mixed.Allocation = initial[1].TreatmentSlices.ToDictionary(s => s.Signature, s => s.Quantity);
        mixed.Allocation["u|a:201"]--;
        Assert.Null(await service.UpdateActualRunAsync(run.Id, form, principal, default));
        Assert.Null(await service.UpdateActualRunAsync(run.Id, form, principal, default));
        var revised = await Read();
        Assert.Equal("u|a:201", Assert.Single(revised[1].TreatmentSlices).Signature);
        Assert.Equal(124, revised.Sum(x => x.AvailableQuantity));
        Assert.Equal(6, await db.BinsRunEntries.CountAsync(e => !e.IsReversed && e.TransactionType == ActualRunTransactionTypes.Depletion
            && e.TreatmentSummarySnapshot!.StartsWith("Manual split")));
        run = await db.ActualRuns.AsNoTracking().SingleAsync();
        var cancel = new CancelActualRunForm { Id = run.Id, ConcurrencyVersion = run.ConcurrencyVersion, Reason = "Reverse test" };
        Assert.Null(await service.CancelActualRunAsync(cancel, principal, default));
        Assert.Null(await service.CancelActualRunAsync(cancel, principal, default));
        var restored = await Read();
        Assert.Equal(514, restored.Sum(p => p.AvailableQuantity));
        Assert.Equal(16, await db.BinsRunEntries.CountAsync(e => e.ReversesBinsRunEntryId != null));
        Assert.Equal(0, await db.RoomInventoryAdjustments.Where(l => l.ActualRunId == run.Id).SumAsync(l => l.ChangeAmount));
        Assert.Equal(5, await db.RoomTreatmentApplicationSources.CountAsync());
        foreach (var original in initial)
        {
            var actual = restored.Single(p => p.Identity.Key == original.Identity.Key);
            Assert.Empty(actual.ReplayDiagnostics);
            Assert.Equal(Totals(original), Totals(actual));
        }
        var report = await new InventoryConservationReportService(db, new CropQc.Web.Services.RoomInventoryLedgerQueryService(db), 2026).AnalyzeAsync(default);
        Assert.True(report.IsReady, JsonSerializer.Serialize(report));
        static string[] Totals(InventoryAvailabilityResult p) => p.Placements.GroupBy(a => (a.Signature, a.First))
            .Select(g => $"{g.Key}: {g.Sum(a => a.Quantity)}").Order().ToArray();
    }

    [InventoryPostgresFact]
    public async Task Invalid_closed_history_and_missing_application_sources_cannot_fund_a_run()
    {
        await using var f = await Fixture.Create(0);
        await using var db = f.CreateDbContext();
        await Seed(db);
        var first = await db.RoomTransfers.SingleAsync(t => t.GrowerLotId == null);
        first.IsReversed = true;
        var audit = await db.AuditLogs.SingleAsync(a => a.EntityName == nameof(ReceiptInventoryOverride));
        audit.AfterValuesJson = "{}";
        await db.SaveChangesAsync();
        var batch = await new InventoryEvidenceLoader(db).LoadAsync(new(9001, [Room]), DateTimeOffset.UtcNow, default);
        foreach (var p in batch.Positions.Where(p => p.Identity.GrowerLotId is A or B))
        {
            Assert.Empty(p.ClosedLedgerIds);
            Assert.False(InventoryAvailabilityResolver.Resolve(p, new()).IsOperable);
            Assert.False(InventoryEventReplay.Replay(p).QuantityConserved);
        }
    }

    [InventoryPostgresFact]
    public async Task Destination_arrival_beats_receiving_date_and_tied_treatments_require_a_known_split()
    {
        await using var f = await Fixture.Create(0);
        await using var db = f.CreateDbContext();
        await Seed(db);
        // The incoming shared pool was received before all five MCP applications.
        // Its final 13-bin destination placement is tied with the last receipt.
        var transfer = await db.RoomTransfers.SingleAsync(t => t.BinCount == 13);
        var pair = await db.RoomInventoryAdjustments.Where(l => l.RoomTransferId == transfer.Id).ToArrayAsync();
        var move = await db.TreatmentLineageMovements.SingleAsync(m => m.RoomTransferId == transfer.Id);
        async Task<PackingPlan> Place(DateTimeOffset at)
        {
            transfer.CreatedAt = transfer.TransferredAt = move.CreatedAt = move.OccurredAt = at;
            foreach (var l in pair) l.CreatedAt = l.AdjustmentAt = at;
            await db.SaveChangesAsync();
            var batch = await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db)).ResolveAsync(
                new(9001, [Room]), new() { IncludePacking = true }, DateTimeOffset.UtcNow);
            var p = batch.Positions.Single(p => p.Identity.GrowerLotId == B);
            Assert.True(p.IsOperable, string.Join(" ", p.ReplayDiagnostics));
            return PackingPlan.Build(p.TreatmentSlices, p.Placements);
        }
        var tie = await Place(Start.AddHours(15));
        Assert.Equal(PackingPlan.Unordered, tie.Allocate(10, null, out _));
        Assert.Null(tie.Allocate(10, new Dictionary<string, int> { ["u|a:205"] = 10 }, out _));
        Assert.Null(tie.Allocate(25, null, out var whole));
        Assert.Equal(25, whole.Sum(p => p.Quantity));
        var last = await Place(Start.AddHours(16));
        Assert.Null(last.Allocate(20, null, out var parts));
        Assert.Equal([("u", 13), ("u|a:205", 7)], parts.Select(p => (p.Signature, p.Quantity)).ToArray());
        var missing = PackingPlan.Build([new("u", "Untreated", 13, InventoryConfidence.Proven, [], [], []),
            new("u|a:205", "Confirmed", 12, InventoryConfidence.Proven, [], [205], [])], []);
        Assert.Equal(PackingPlan.Unordered, missing.Allocate(10, null, out _));
        var source = await db.RoomTreatmentApplicationSources.SingleAsync(s => s.RoomTreatmentApplicationId == 201);
        source.BinsTreated--;
        await db.SaveChangesAsync();
        var evidence = (await new InventoryEvidenceLoader(db).LoadAsync(new(9001, [Room]), DateTimeOffset.UtcNow, default))
            .Positions.Single(p => p.Identity.GrowerLotId == B);
        Assert.False(InventoryAvailabilityResolver.Resolve(evidence, new()).IsOperable);
        Assert.Contains(InventoryEventReplay.Replay(evidence).UnresolvedEvents, x => x.Contains("Application 201"));
    }

    [InventoryPostgresFact]
    public async Task Two_sessions_cannot_commit_the_same_preview_twice()
    {
        await using var f = await Fixture.Create(0);
        await using (var db = f.CreateDbContext()) await Seed(db);
        var factory = new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection);
        await using var left = factory.CreateDbContext();
        await using var right = factory.CreateDbContext();
        var actor = CanonicalReceivingWorkflowTests.Operator().HttpContext!.User;
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BinsRunService Service(CropQcDbContext db, IInventoryCommandObserver? observer = null) => new(db,
            new CanonicalOutsideWorkflowTests.Access(), NullLogger<BinsRunService>.Instance, canonicalCommands:
                new InventoryCommandExecutor(factory, observer, new CanonicalRunExpectationWriter()));
        var slow = Service(left, new Observer((stage, attempt) =>
        {
            if (stage != "Resolved" || attempt != 1) return Task.CompletedTask;
            reached.TrySetResult();
            return release.Task.WaitAsync(TimeSpan.FromSeconds(45));
        }));
        var page = await slow.GetPageAsync(new() { Section = "Actual", WarehouseId = 9001, RoomIds = [Room] }, actor, default);
        var option = page.AvailableInventory.First(x => x.GrowerLotId == B);
        var desk = await left.SalesDesks.Where(x => x.IsActive).Select(x => x.Id).FirstAsync();
        ActualRunForm Form() => new()
        {
            RunFacilityWarehouseId = 9001,
            RunAt = Start.AddMonths(1),
            SalesDeskId = desk,
            Lines = [new() { InventoryKey = option.InventoryKey, CanonicalFingerprint = option.CanonicalFingerprint,
                PackingMode = "Automatic", BinsRun = 30 }]
        };
        var pending = slow.CreateActualRunAsync(Form(), actor, default);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(45));
        try { Assert.Null(await Service(right).CreateActualRunAsync(Form(), actor, default)); }
        finally { release.TrySetResult(); }
        Assert.NotNull(await pending);
        Assert.Equal(1, await right.ActualRuns.CountAsync());
        Assert.Equal(30, await right.BinsRunEntries.SumAsync(e => e.BinsRun));
        Assert.Equal(484, await f.Physical());
    }

    internal static async Task Seed(CropQcDbContext db)
    {
        var actor = await db.Users.SingleAsync(x => x.Id == 8000);
        actor.EmploymentFacility = "WP"; actor.EmploymentEffectiveAt = Start.AddDays(-1);
        foreach (var id in new[] { A, B, C }) db.GrowerLots.Add(new() { Id = id, Grower = "Packing", LotNumber = Lot(id) });
        db.TreatmentChemicals.Add(new()
        {
            Id = 7000,
            ProductName = "MCP",
            Crop = "Apple",
            ApplicationLevel = "Receiving",
            Unit = "g",
            Currency = "USD",
            CreatedAt = Start,
            UpdatedAt = Start
        });
        long sequence = 30000;
        RoomInventoryAdjustment Ledger(int id, int room, int delta, int hour, string kind, long? receipt, bool legacy = false)
        {
            var when = Start.AddHours(hour);
            var row = new RoomInventoryAdjustment
            {
                Id = ++sequence,
                CropYear = 2026,
                ReceiptId = receipt,
                WarehouseId = 9001,
                RoomId = room,
                FruitProfileId = 9004,
                GrowerLotId = legacy ? null : id,
                GrowerName = "Packing",
                LotNumber = Lot(id),
                VarietyCode = "CGAL",
                ChangeAmount = delta,
                NewBinCount = Math.Max(0, delta),
                AdjustmentType = kind,
                AdjustmentAt = when,
                CreatedAt = when,
                CreatedByUserId = 8000
            };
            db.Add(row);
            return row;
        }
        long Receive(int id, int room, int qty, int hour, bool legacy = false)
        {
            var rid = ++sequence;
            db.Receipts.Add(new()
            {
                Id = rid,
                CropYear = 2026,
                CompuTechReceiptId = $"TR{rid}",
                WarehouseId = 9001,
                RoomId = room,
                FruitProfileId = 9004,
                GrowerLotId = legacy ? null : id,
                GrowerNumber = Lot(id),
                GrowerName = "Packing",
                LotCode = Lot(id),
                BinCount = qty,
                ReceivedAt = Start.AddHours(hour),
                CreatedAt = Start.AddHours(hour),
                UpdatedAt = Start.AddHours(hour)
            });
            Ledger(id, room, qty, hour, "ReceiptAdd", rid, legacy);
            return rid;
        }
        TreatmentLineageSegment Segment(int id, int room, int qty, int hour, long? receipt = null, string signature = "u")
        {
            var segment = new TreatmentLineageSegment
            {
                Id = ++sequence,
                WarehouseId = 9001,
                RoomId = room,
                CropYear = 2026,
                GrowerLotId = id,
                FruitProfileId = 9004,
                IdentityKey = Key(id),
                GrowerNumberSnapshot = Lot(id),
                GrowerNameSnapshot = "Packing",
                LotNumberSnapshot = Lot(id),
                VarietyCodeSnapshot = "CGAL",
                ProductionTypeSnapshot = "Conventional",
                IsOrganicSnapshot = false,
                TreatmentState = signature == "u" ? "Untreated" : "Confirmed",
                TreatmentSignature = signature,
                ReceiptId = receipt,
                CurrentBins = qty,
                CreatedAt = Start.AddHours(hour),
                UpdatedAt = Start.AddHours(hour)
            };
            db.Add(segment);
            return segment;
        }
        void Transfer(int id, int from, int to, int qty, int hour, long? receipt, TreatmentLineageSegment? source, TreatmentLineageSegment? target)
        {
            var tid = ++sequence;
            var when = Start.AddHours(hour);
            db.RoomTransfers.Add(new()
            {
                Id = tid,
                OperationKey = $"move-{tid}",
                SourceWarehouseId = 9001,
                DestinationWarehouseId = 9001,
                SourceRoomId = from,
                DestinationRoomId = to,
                CropYear = 2026,
                GrowerLotId = source == null ? null : id,
                FruitProfileId = 9004,
                GrowerName = "Packing",
                LotNumber = Lot(id),
                VarietyCode = "CGAL",
                BinCount = qty,
                Reason = "Load",
                TransferredAt = when,
                CreatedAt = when,
                CreatedByUserId = 8000
            });
            Ledger(id, from, -qty, hour, "TransferOut", receipt, source == null).RoomTransferId = tid;
            Ledger(id, to, qty, hour, "TransferIn", receipt, source == null).RoomTransferId = tid;
            if (source != null) db.TreatmentLineageMovements.Add(new()
            {
                Id = ++sequence,
                OperationKey = $"movement-{tid}",
                MovementType = "Transfer",
                SourceSegment = source,
                DestinationSegment = target,
                SourceRoomId = from,
                DestinationRoomId = to,
                IdentityKey = Key(id),
                TreatmentStateSnapshot = "Untreated",
                TreatmentSignatureSnapshot = "u",
                BinCount = qty,
                RoomTransferId = tid,
                CreatedByUserId = 8000,
                OccurredAt = when,
                CreatedAt = when
            });
        }

        var old = Receive(A, Room, 24, 1, true);
        Transfer(A, Room, Other, 24, 2, old, null, null);
        Receive(A, Room, 44, 10);
        Receive(A, Other, 11, 3);
        Transfer(A, Other, Room, 11, 11, null, Segment(A, Other, 0, 3), Segment(A, Room, 11, 11));

        var one = Receive(B, Room, 24, 1);
        var two = Receive(B, Room, 20, 2);
        db.Receipts.Local.Single(r => r.Id == two).BinCount = 24;
        var delta = Ledger(B, Room, 4, 3, "ReceiptAdminOverride", two);
        var changeId = Guid.NewGuid();
        delta.ReceiptInventoryOverrideId = changeId;
        string Snapshot(int binCount) => JsonSerializer.Serialize(new
        {
            id = two,
            warehouseId = 9001,
            roomId = Room,
            cropYear = 2026,
            fruitProfileId = 9004,
            growerLotId = B,
            binCount,
            isDeleted = false
        });
        db.ReceiptInventoryOverrides.Add(new()
        {
            Id = changeId,
            ActionType = ReceiptInventoryOverrideActionTypes.QuantityCorrection,
            ReceiptId = two,
            OldReceiptBinCount = 20,
            NewReceiptBinCount = 24,
            InventoryDelta = 4,
            CurrentInventoryBefore = 44,
            CurrentInventoryAfter = 48,
            AdministratorUserId = 8000,
            Reason = "Count",
            OperationKey = "legacy-increase",
            CreatedAt = delta.CreatedAt,
            BeforeReceiptSnapshotJson = Snapshot(20),
            AfterReceiptSnapshotJson = Snapshot(24),
            AffectedInventorySnapshotJson = "[]",
            ExpectedAdjustmentCount = 1,
            IsComplete = true
        });
        db.AuditLogs.Add(new()
        {
            Action = ReceiptInventoryOverrideActionTypes.QuantityCorrection,
            EntityName = nameof(ReceiptInventoryOverride),
            EntityKey = changeId.ToString(),
            UserId = 8000,
            CreatedAt = delta.CreatedAt,
            BeforeValuesJson = Snapshot(20),
            AfterValuesJson = JsonSerializer.Serialize(new
            {
                afterReceiptSnapshotJson = Snapshot(24),
                inventoryDelta = 4,
                ledgerAdjustments = new[] { new { warehouseId = 9001, roomId = Room, changeAmount = 4, newBinCount = 4 } }
            })
        });
        var from = Segment(B, Other, 0, 4);
        var prior = Segment(B, Room, 0, 1);
        prior.Disposition = "Historical"; prior.RetiredQuantity = 0; prior.RetiredAt = Start.AddHours(4);
        Transfer(B, Room, Other, 48, 4, one, prior, from);
        Receive(B, Other, 129, 5);
        var pool = Segment(B, Room, 177, 6);
        var hour = 6;
        foreach (var bins in new[] { 84, 48, 32, 13 }) Transfer(B, Other, Room, bins, hour++, null, from, pool);
        long app = 200;
        foreach (var bins in new[] { 18, 20, 28, 20, 12 })
        {
            var receipt = Receive(B, Room, bins, ++hour);
            var signature = $"u|a:{++app}";
            var when = Start.AddHours(hour).AddMinutes(5);
            var segment = Segment(B, Room, bins, hour, receipt, signature);
            var application = new RoomTreatmentApplication
            {
                Id = app,
                OperationKey = $"apply-{app}",
                TreatmentChemicalId = 7000,
                ApplicationLevel = "Receiving",
                ReceiptId = receipt,
                WarehouseId = 9001,
                RoomId = Room,
                AppliedAt = when,
                AppliedByUserId = 8000,
                TotalBinsSnapshot = bins,
                ProductNameSnapshot = "MCP",
                CropSnapshot = "Apple",
                UnitSnapshot = "g",
                CurrencySnapshot = "USD",
                CreatedAt = when,
                CreatedByUserId = 8000
            };
            application.Sources.Add(new()
            {
                CropYear = 2026,
                GrowerLotId = B,
                FruitProfileId = 9004,
                ReceiptId = receipt,
                IdentityKey = Key(B),
                GrowerNameSnapshot = "Packing",
                LotNumberSnapshot = Lot(B),
                VarietyCodeSnapshot = "CGAL",
                ProductionTypeSnapshot = "Conventional",
                IsOrganicSnapshot = false,
                BinsTreated = bins,
                PriorTreatmentSignature = "u",
                ResultTreatmentSignature = signature
            });
            segment.Applications.Add(new() { RoomTreatmentApplicationId = app, Sequence = 1 });
            db.Add(application);
        }
        Receive(C, Room, 52, 1); Receive(C, Room, 44, 2); Receive(C, Other, 88, 3);
        Transfer(C, Other, Room, 88, 4, null, Segment(C, Other, 0, 3), Segment(C, Room, 88, 4));
        await db.SaveChangesAsync();
    }
}
