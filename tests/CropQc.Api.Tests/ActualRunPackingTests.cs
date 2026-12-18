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
    private static readonly DateTimeOffset Start = new(2026, 8, 17, 14, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Packed = new(2026, 12, 2, 20, 0, 0, TimeSpan.Zero);
    // Preserve the supported Pacific arrival dates. Times within a day are
    // synthetic ordering markers, not assertions about physical bin identity.
    private static DateTimeOffset When(int lot, int step) => step switch
    {
        50 => Packed.AddDays(-1),
        51 => Packed.AddDays(3),
        _ => Start.AddDays(lot switch
        {
            A => step switch { 10 => 12, 11 => 15, _ => 0 },
            B => step switch { <= 3 => 2, <= 5 => 3, 6 => 8, <= 9 => 9, <= 13 => 10, _ => 11 },
            _ => step == 4 ? 9 : 5
        }).AddMinutes(30 * step)
    };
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
        Assert.All(initial.Take(2), p => Assert.NotEqual(InventoryConfidence.Proven, p.ReceiptProvenance.Confidence));
        // The third transfer drained one fully documented receipt. ADR-010 can
        // now carry its exact ancestry even when the old movement omitted it.
        Assert.Equal(InventoryConfidence.Proven, initial[2].ReceiptProvenance.Confidence);
        Assert.Equal(3, initial[2].ReceiptProvenance.ReceiptIds.Length);
        Assert.Equal(await db.Receipts.Where(r => r.GrowerLotId == C && r.BinCount == 88).Select(r => r.Id).SingleAsync(),
            initial[2].Placements.Single(p => p.Quantity == 88).ReceiptId);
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
            RunAt = Packed,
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
        Assert.Equal(When(B, 6), Assert.Single(after[1].Placements).First);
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
    public async Task Destination_arrival_beats_receiving_date_and_exact_ties_use_original_ledger_when_receipt_missing()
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
        var tie = await Place(When(B, 15));
        Assert.Null(tie.Allocate(10, null, out var ordered));
        Assert.Equal("u", Assert.Single(ordered).Signature);
        Assert.Null(tie.Allocate(10, new Dictionary<string, int> { ["u|a:205"] = 10 }, out _));
        Assert.Null(tie.Allocate(25, null, out var whole));
        Assert.Equal(25, whole.Sum(p => p.Quantity));
        var last = await Place(When(B, 16));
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

    [InventoryPostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_sessions_cannot_commit_the_same_preview_twice(bool backdated)
    {
        await using var f = await Fixture.Create(0);
        await using (var db = f.CreateDbContext()) await Seed(db, chronology: backdated);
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
            if (stage != (backdated ? "ChronologyPlanned" : "Resolved") || attempt != 1) return Task.CompletedTask;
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
        if (backdated)
        {
            var later = Form();
            later.RunAt = Packed.AddDays(15);
            later.Lines[0].BinsRun = 19;
            Assert.Null(await Service(right).CreateActualRunAsync(later, actor, default));
            page = await slow.GetPageAsync(new() { Section = "Actual", WarehouseId = 9001, RoomIds = [Room] }, actor, default);
            option = page.AvailableInventory.First(x => x.GrowerLotId == B);
        }
        var pending = slow.CreateActualRunAsync(Form(), actor, default);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(45));
        try { Assert.Null(await Service(right).CreateActualRunAsync(Form(), actor, default)); }
        finally { release.TrySetResult(); }
        Assert.NotNull(await pending);
        if (backdated)
        {
            Assert.Equal(2, await right.ActualRuns.CountAsync());
            Assert.Equal(3, await right.ActualRunRevisions.CountAsync());
            Assert.Equal(1, await right.Set<CropQc.Data.Exceptions.ExceptionEvent>().CountAsync(e => e.Kind == "AccountingRevisionQueued"));
            Assert.Equal(392, await f.Physical());
            return;
        }
        Assert.Equal(1, await right.ActualRuns.CountAsync());
        Assert.Equal(30, await right.BinsRunEntries.SumAsync(e => e.BinsRun));
        Assert.Equal(484, await f.Physical());
    }

    private sealed class RecordingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Packed.AddDays(7);
    }

    [InventoryPostgresFact]
    public async Task December_second_uses_late_recorded_first_arrival_and_preserves_fifth_treatment()
    {
        await using var f = await Fixture.Create(0);
        await using (var seed = f.CreateDbContext()) await Seed(seed, december: true);
        var factory = new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection);
        await using var db = factory.CreateDbContext();
        var principal = CanonicalReceivingWorkflowTests.Operator().HttpContext!.User;
        var executor = new InventoryCommandExecutor(factory, runExpectations: new CanonicalRunExpectationWriter(), clock: new RecordingClock());
        var service = new BinsRunService(db, new CanonicalOutsideWorkflowTests.Access(), NullLogger<BinsRunService>.Instance, canonicalCommands: executor);
        var page = await service.GetPageAsync(new() { Section = "Actual", WarehouseId = 9001, RoomIds = [Room], PackingAt = Packed }, principal, default);
        var option = page.AvailableInventory.Single(x => x.TreatmentSignature == "u");
        var plan = option.PackingPlan!;
        Assert.Null(plan.Allocate(200, null, out var proposed));
        var arrival = Assert.Single(proposed);
        Assert.Equal(("u", 200, Packed.AddDays(-1)), (arrival.Signature, arrival.Quantity, arrival.First!.Value));
        Assert.Contains("ReceiptAdd", plan.Allocate(100, new Dictionary<string, int> { ["u|a:201"] = 100 }, out _));
        var before = await f.Snapshot();
        var command = await f.Command(InventoryCommandKind.Dump, 100);
        var future = new PackingPortion("u|a:201", 100, Packed.AddDays(3), Packed.AddDays(3), null);
        foreach (var manual in new[] { false, true })
        {
            var forged = command with
            {
                EffectiveAt = Packed,
                Lines = [command.Lines[0] with
                { TreatmentSignature = future.Signature, Packing = new(manual, 100, [future]) }]
            };
            Assert.NotEqual(InventoryCommandStatus.Committed, (await executor.ExecuteAsync(forged)).Status);
        }
        // Fruit arrived, but the receiving application five minutes later already
        // committed every bin. Neither the prior nor the later signature may be used.
        var application = Packed.AddDays(3).AddMinutes(2);
        var conflict = await executor.ExecuteAsync(command with
        {
            EffectiveAt = application,
            Lines = [command.Lines[0] with
            { Packing = new(false, 100, [arrival with { Quantity = 100 }]) }]
        });
        Assert.Contains("application 201", conflict.Detail);
        Assert.Equal(before, await f.Snapshot());
        var form = new ActualRunForm
        {
            RunFacilityWarehouseId = 9001,
            SalesDeskId = await db.SalesDesks.Where(d => d.IsActive).Select(d => d.Id).FirstAsync(),
            RunAt = Packed,
            Lines = [new() { InventoryKey = option.InventoryKey, CanonicalFingerprint = option.CanonicalFingerprint,
                PackingMode = "Automatic", BinsRun = 200, Allocation = new() { ["u"] = 200, ["u|a:201"] = 0 } }]
        };
        Assert.Null(await service.CreateActualRunAsync(form, principal, default));
        var entry = await db.BinsRunEntries.AsNoTracking().SingleAsync();
        Assert.Equal(("u", Packed, Packed.AddDays(7)), (entry.TreatmentSignatureSnapshot, entry.RunAt, entry.CreatedAt));
        Assert.Equal(200, await f.Physical());
        var remaining = Assert.Single((await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db))
            .ResolveAsync(new(9001, [Room]), new() { IncludePacking = true }, DateTimeOffset.UtcNow)).Positions);
        Assert.Empty(remaining.ReplayDiagnostics);
        Assert.Equal([("u", 100), ("u|a:201", 100)], remaining.Placements.OrderBy(p => p.Signature).Select(p => (p.Signature, p.Quantity)).ToArray());
        Assert.Equal(100, await db.RoomTreatmentApplicationSources.SumAsync(a => a.BinsTreated));
    }

    [InventoryPostgresTheory]
    [InlineData(InventoryCommandKind.Loss)]
    [InlineData(InventoryCommandKind.RoomMove)]
    [InlineData(InventoryCommandKind.DirectTransfer)]
    [InlineData(InventoryCommandKind.Dump)]
    public async Task Later_commitments_reserve_their_original_stock(InventoryCommandKind kind)
    {
        await using var f = await Fixture.Create(0);
        await using (var seed = f.CreateDbContext()) await Seed(seed, december: true);
        var later = (await f.Command(kind, 100)) with { EffectiveAt = Packed.AddDays(1) };
        if (kind == InventoryCommandKind.DirectTransfer)
        {
            await using var setup = f.CreateDbContext();
            setup.Rooms.Add(new() { Id = 9008, WarehouseId = 1, Code = "OTHER-SITE", Name = "Cross-site destination" });
            await setup.SaveChangesAsync();
            later = later with { Lines = [later.Lines[0] with { Destination = new(1, 9008) }] };
        }
        var committed = await f.Execute(later);
        Assert.True(committed.Status == InventoryCommandStatus.Committed, committed.Detail);
        if (kind == InventoryCommandKind.DirectTransfer)
        {
            var onward = (await f.Command(kind, 60, 9008, 1)) with { EffectiveAt = Packed.AddDays(2) };
            var moved = await f.Execute(onward);
            Assert.True(moved.Status == InventoryCommandStatus.Committed, moved.Detail);
        }
        var before = await f.Snapshot();
        await using var db = f.CreateDbContext();
        var position = Assert.Single((await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db)).ResolveAsync(
            new(9001, [Room]), new() { IncludePacking = true, AllowIndependentCohorts = true }, DateTimeOffset.UtcNow)).Positions);
        var plan = PackingPlan.ForRun(position, Packed);
        var debit = await db.RoomInventoryAdjustments.AsNoTracking().SingleAsync(l => l.RoomId == Room && l.ChangeAmount < 0);
        Assert.Contains($"{debit.AdjustmentType} ledger {debit.Id}", plan.Allocate(250, null, out _));
        Assert.Null(plan.Allocate(200, null, out _));
        var rejected = await f.Execute((await f.Command(InventoryCommandKind.Dump, 250)) with { EffectiveAt = Packed });
        Assert.NotEqual(InventoryCommandStatus.Committed, rejected.Status);
        Assert.Equal(before, await f.Snapshot());
        if (kind == InventoryCommandKind.DirectTransfer)
        {
            var supported = await f.Execute((await f.Command(InventoryCommandKind.Dump, 200)) with { EffectiveAt = Packed });
            Assert.True(supported.Status == InventoryCommandStatus.Committed, supported.Detail);
            Assert.Equal(40, await db.RoomInventoryAdjustments.Where(l => l.WarehouseId == 1 && l.RoomId == 9008).SumAsync(l => l.ChangeAmount));
            Assert.Equal(60, await f.Physical(Other));
            Assert.Equal(100, await f.Physical(Room));
            Assert.Equal(2, await db.RoomTransfers.CountAsync());
            Assert.All(await db.RoomInventoryAdjustments.Where(l => l.RoomTransferId != null)
                .GroupBy(l => l.RoomTransferId).Select(g => g.Sum(l => l.ChangeAmount)).ToListAsync(), net => Assert.Equal(0, net));
        }
    }

    [InventoryPostgresTheory]
    [InlineData("Locked")]
    [InlineData("CancelLater")]
    [InlineData("Reduce")]
    [InlineData("Cancel")]
    [InlineData("Remove")]
    [InlineData("MoveDate")]
    [InlineData("Room")]
    [InlineData("Identity")]
    public async Task Backdated_four_lots_revise_only_automatic_accounting_and_preserve_frozen_history(string action)
    {
        await using var f = await Fixture.Create(0);
        await using (var seed = f.CreateDbContext()) await Seed(seed, chronology: true, otherRoom: action == "Room");
        var factory = new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection);
        await using var db = factory.CreateDbContext();
        var principal = CanonicalReceivingWorkflowTests.Operator().HttpContext!.User;
        var service = new BinsRunService(db, new CanonicalOutsideWorkflowTests.Access(), NullLogger<BinsRunService>.Instance,
            canonicalCommands: new InventoryCommandExecutor(factory, runExpectations: new CanonicalRunExpectationWriter()));
        async Task<ActualRunForm> Form(int day, params (int Lot, int Quantity)[] amounts)
        {
            var at = Packed.AddDays(day - 2);
            var page = await service.GetPageAsync(new() { Section = "Actual", WarehouseId = 9001, RoomIds = [Room], PackingAt = at }, principal, default);
            var form = new ActualRunForm
            {
                RunAt = at,
                RunFacilityWarehouseId = 9001,
                SalesDeskId = await db.SalesDesks.Where(x => x.IsActive).Select(x => x.Id).FirstAsync(),
                Lines = []
            };
            foreach (var (lot, quantity) in amounts)
            {
                var option = page.AvailableInventory.First(x => x.GrowerLotId == lot);
                form.Lines.Add(new()
                {
                    InventoryKey = option.InventoryKey,
                    BinsRun = quantity,
                    PackingMode = "Automatic",
                    CanonicalFingerprint = option.CanonicalFingerprint
                });
            }
            return form;
        }
        Assert.Null(await service.CreateActualRunAsync(await Form(17, (B, 19)), principal, default));
        var original = await db.BinsRunEntries.AsNoTracking().SingleAsync();
        var frozen = await db.RunExpectations.AsNoTracking().SingleAsync();
        var earlier = await Form(10, (A, 1), (C, 123), (C + 1, 157), (B, 80));
        var baseline = await f.Snapshot();
        var interrupted = new BinsRunService(db, new CanonicalOutsideWorkflowTests.Access(), NullLogger<BinsRunService>.Instance,
            canonicalCommands: new InventoryCommandExecutor(factory, new Observer((stage, _) =>
                stage == "ChronologyReallocated" ? throw new InvalidOperationException("Interrupt reallocation") : Task.CompletedTask),
                new CanonicalRunExpectationWriter()));
        Assert.Contains("Interrupt reallocation", await interrupted.CreateActualRunAsync(earlier, principal, default));
        Assert.Equal(baseline, await f.Snapshot());
        Assert.Null(await service.CreateActualRunAsync(earlier, principal, default));
        Assert.Contains("19 bins reallocated", earlier.AccountingSummary);
        var saved = await f.Snapshot();
        Assert.Null(await service.CreateActualRunAsync(earlier, principal, default));
        Assert.Equal(saved, await f.Snapshot());
        var entries = await db.BinsRunEntries.AsNoTracking().Where(b => !b.IsReversed
            && b.TransactionType == ActualRunTransactionTypes.Depletion).ToArrayAsync();
        Assert.Equal(361, entries.Where(b => b.RunAt == earlier.RunAt).Sum(b => b.BinsRun));
        var allocations = await InventoryEvidenceLoader.ReadPackingAsync(db, entries.Select(b => b.InventoryAdjustmentId)
            .Append(original.InventoryAdjustmentId), default);
        Assert.Equal(990L, Assert.Single(allocations[original.InventoryAdjustmentId].Portions).ReceiptId);
        (long?, int)[] Parts(int day) => entries.Where(b => b.GrowerLotId == B && b.RunAt == (day == 18 ? Packed.AddDays(15).AddHours(2) : Packed.AddDays(day - 2)))
            .SelectMany(b => allocations[b.InventoryAdjustmentId].Portions).Select(p => (p.ReceiptId, p.Quantity)).OrderByDescending(p => p.ReceiptId).ToArray();
        Assert.Equal([(990L, 44), (986L, 36)], Parts(10));
        Assert.Equal([(986L, 8), (950L, 11)], Parts(17));
        Assert.Equal(61, await f.Physical());
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.Action == "AutomaticPackingRevision"));
        Assert.Equal(1, await db.Set<CropQc.Data.Exceptions.ExceptionEvent>().CountAsync(e => e.Kind == "AccountingRevisionQueued"));
        Assert.Equal(3, await db.RunExpectations.CountAsync());
        Assert.Equal(19, (await db.RunExpectations.AsNoTracking().SingleAsync(x => x.Id == frozen.Id)).TotalBins);
        var final = (await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db)).ResolveAsync(
            new(9001, [Room]), new() { IncludePacking = true }, DateTimeOffset.UtcNow)).Positions.Single(p => p.Identity.GrowerLotId == B);
        Assert.Equal([(950L, 13), (956L, 24), (961L, 24)], final.Placements.OrderBy(p => p.ReceiptId).Select(p => (p.ReceiptId, p.Quantity)).ToArray());
        if (action == "Locked")
        {
            var first = await db.ActualRuns.AsNoTracking().SingleAsync(x => x.RunAt == earlier.RunAt);
            await using var fixture = f.CreateDbContext();
            var finalized = await fixture.BinsRunEntries.FirstAsync(b => b.ActualRunId == original.ActualRunId && !b.IsReversed
                && b.TransactionType == ActualRunTransactionTypes.Depletion);
            finalized.IsReconciled = true;
            await fixture.SaveChangesAsync();
            var locked = await f.Snapshot();
            var request = new CancelActualRunForm { Id = first.Id, ConcurrencyVersion = first.ConcurrencyVersion, Reason = "Respect finalized reporting" };
            Assert.Contains($"Run {original.ActualRunId} has protected", await service.CancelActualRunAsync(request, principal, default));
            Assert.Equal(locked, await f.Snapshot());
            Assert.Equal(1, await db.Set<CropQc.Data.Exceptions.ExceptionEvent>().CountAsync(e => e.Kind == "AccountingRevisionQueued"));
            return;
        }
        if (action is "Cancel" or "Remove" or "MoveDate" or "Room" or "Identity")
        {
            var run = await db.ActualRuns.AsNoTracking().SingleAsync(r => r.RunAt == earlier.RunAt);
            if (action == "Cancel")
            {
                var request = new CancelActualRunForm { Id = run.Id, ConcurrencyVersion = run.ConcurrencyVersion, Reason = "Earlier production cancelled" };
                var beforeCancel = await f.Snapshot();
                Assert.Contains("Interrupt reallocation", await interrupted.CancelActualRunAsync(request, principal, default));
                Assert.Equal(beforeCancel, await f.Snapshot());
                Assert.Null(await service.CancelActualRunAsync(request, principal, default));
                Assert.Contains("19 bins reallocated", request.AccountingSummary);
                var snapshot = await f.Snapshot();
                Assert.Null(await service.CancelActualRunAsync(request, principal, default));
                Assert.Equal(snapshot, await f.Snapshot());
            }
            else
            {
                var time = action == "MoveDate" ? Packed.AddDays(15).AddHours(2) : run.RunAt;
                var edit = await service.GetPageAsync(new()
                {
                    Section = "Actual",
                    EditActualRunId = run.Id,
                    WarehouseId = 9001,
                    RoomIds = [Room, Other],
                    PackingAt = time
                }, principal, default);
                var change = new ActualRunForm
                {
                    Id = run.Id,
                    ConcurrencyVersion = run.ConcurrencyVersion,
                    CorrectionReason = action,
                    SalesDeskId = earlier.SalesDeskId,
                    RunAt = time,
                    RunFacilityWarehouseId = 9001,
                    Lines = []
                };
                foreach (var line in earlier.Lines)
                {
                    if (line.BinsRun == 80 && action == "Remove") continue;
                    if (action == "Identity" && line.BinsRun != 80) continue;
                    var option = action == "Identity" ? edit.AvailableInventory.First(x => x.GrowerLotId == C)
                        : action == "Room" && line.BinsRun == 80 ? edit.AvailableInventory.First(x => x.GrowerLotId == B && x.RoomId == Other)
                        : edit.AvailableInventory.First(x => x.InventoryKey == line.InventoryKey);
                    change.Lines.Add(new()
                    {
                        InventoryKey = option.InventoryKey,
                        BinsRun = line.BinsRun,
                        PackingMode = "Automatic",
                        CanonicalFingerprint = option.CanonicalFingerprint
                    });
                }
                Assert.Null(await service.UpdateActualRunAsync(run.Id, change, principal, default));
                var snapshot = await f.Snapshot();
                Assert.Null(await service.UpdateActualRunAsync(run.Id, change, principal, default));
                Assert.Equal(snapshot, await f.Snapshot());
            }
            entries = await db.BinsRunEntries.AsNoTracking().Where(b => !b.IsReversed
                && b.TransactionType == ActualRunTransactionTypes.Depletion).ToArrayAsync();
            allocations = await InventoryEvidenceLoader.ReadPackingAsync(db, entries.Select(b => b.InventoryAdjustmentId), default);
            Assert.Equal([(990L, 19)], Parts(17));
            Assert.Equal(19, entries.Where(b => b.ActualRunId == original.ActualRunId).Sum(b => b.BinsRun));
            var previousRun = await db.ActualRuns.AsNoTracking().SingleAsync(x => x.Id == original.ActualRunId);
            Assert.Equal((ActualRunStatuses.Active, 3), (previousRun.Status, previousRun.CurrentRevisionNumber));
            Assert.Equal(3, await db.RunExpectations.CountAsync(e => e.ActualRunId == previousRun.Id && e.TotalBins == 19));
            var remaining = (await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db)).ResolveAsync(
                new(9001, [Room]), new() { IncludePacking = true }, DateTimeOffset.UtcNow)).Positions.Single(p => p.Identity.GrowerLotId == B);
            if (action == "MoveDate")
            {
                Assert.Equal([(990L, 25), (986L, 44), (950L, 11)], Parts(18));
                Assert.Equal(61, remaining.AuthoritativeQuantity);
            }
            else
            {
                Assert.Equal(141, remaining.AuthoritativeQuantity);
                Assert.Equal([(950L, 24), (956L, 24), (961L, 24), (986L, 44), (990L, 25)], remaining.Placements
                    .GroupBy(p => p.ReceiptId).OrderBy(g => g.Key).Select(g => (g.Key, g.Sum(p => p.Quantity))).ToArray());
            }
            var active = entries.Where(e => e.ActualRunId == run.Id).ToArray();
            Assert.Equal(action switch { "Cancel" => 0, "Remove" => 281, "Identity" => 80, _ => 361 }, active.Sum(e => e.BinsRun));
            if (action == "Remove") Assert.Equal([1, 123, 157], active.Select(e => e.BinsRun).Order().ToArray());
            if (action == "Identity") Assert.Equal(C, Assert.Single(active).GrowerLotId);
            if (action == "Room") Assert.Equal(Other, active.Single(e => e.GrowerLotId == B).RoomId);
            Assert.Equal(160, await db.RoomTreatmentApplicationSources.SumAsync(s => s.BinsTreated));
            Assert.Equal(2, await db.Set<CropQc.Data.Exceptions.ExceptionEvent>().CountAsync(e => e.Kind == "AccountingRevisionQueued"));
            Assert.Equal(2, await db.AuditLogs.CountAsync(a => a.Action == "AutomaticPackingRevision"));
            Assert.Empty(remaining.ReplayDiagnostics);
            return;
        }
        if (action == "Reduce")
        {
            var run = await db.ActualRuns.AsNoTracking().SingleAsync(r => r.RunAt == earlier.RunAt);
            var edit = await service.GetPageAsync(new()
            {
                Section = "Actual",
                EditActualRunId = run.Id,
                WarehouseId = 9001,
                RoomIds = [Room],
                PackingAt = run.RunAt
            }, principal, default);
            var change = new ActualRunForm
            {
                Id = run.Id,
                ConcurrencyVersion = run.ConcurrencyVersion,
                CorrectionReason = "Correct reported bins",
                SalesDeskId = earlier.SalesDeskId,
                RunAt = run.RunAt,
                RunFacilityWarehouseId = 9001,
                Lines = [.. earlier.Lines.Select(l => new ActualRunLineForm
                {
                    InventoryKey = l.InventoryKey, BinsRun = l.BinsRun == 80 ? 70 : l.BinsRun, PackingMode = "Automatic",
                    CanonicalFingerprint = edit.AvailableInventory.First(x => x.InventoryKey == l.InventoryKey).CanonicalFingerprint
                })]
            };
            Assert.Null(await service.UpdateActualRunAsync(run.Id, change, principal, default));
            Assert.Contains("19 bins reallocated", change.AccountingSummary);
            Assert.Equal(71, await f.Physical());
            entries = await db.BinsRunEntries.AsNoTracking().Where(b => !b.IsReversed
                && b.TransactionType == ActualRunTransactionTypes.Depletion).ToArrayAsync();
            allocations = await InventoryEvidenceLoader.ReadPackingAsync(db, entries.Select(b => b.InventoryAdjustmentId), default);
            Assert.Equal([(990L, 44), (986L, 26)], Parts(10));
            Assert.Equal([(986L, 18), (950L, 1)], Parts(17));
            Assert.Equal(2, await db.Set<CropQc.Data.Exceptions.ExceptionEvent>().CountAsync(e => e.Kind == "AccountingRevisionQueued"));
            return;
        }
        var revised = await db.ActualRuns.AsNoTracking().SingleAsync(r => r.Id == original.ActualRunId);
        var cancel = new CancelActualRunForm { Id = revised.Id, ConcurrencyVersion = revised.ConcurrencyVersion, Reason = "Verify exact restoration" };
        Assert.Null(await service.CancelActualRunAsync(cancel, principal, default));
        Assert.Null(await service.CancelActualRunAsync(cancel, principal, default));
        Assert.Equal(80, await f.Physical());
        var restored = (await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db)).ResolveAsync(
            new(9001, [Room]), new() { IncludePacking = true }, DateTimeOffset.UtcNow)).Positions.Single(p => p.Identity.GrowerLotId == B);
        Assert.Equal(8, restored.Placements.Where(p => p.ReceiptId == 986).Sum(p => p.Quantity));
        Assert.Equal(24, restored.Placements.Where(p => p.ReceiptId == 950).Sum(p => p.Quantity));
        Assert.DoesNotContain(restored.Placements, p => p.ReceiptId == 990);
    }

    [InventoryPostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordered_and_protected_runs_preserve_receipt_and_application_totals(bool protectLater)
    {
        await using var f = await Fixture.Create(0);
        await using var db = f.CreateDbContext();
        await Seed(db, chronology: true);
        async Task Record(int day, int bins, bool manual = false)
        {
            var at = Packed.AddDays(day - 2);
            var p = (await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db)).ResolveAsync(
                new(9001, [Room]), new() { IncludePacking = true }, DateTimeOffset.UtcNow)).Positions.Single(p => p.Identity.GrowerLotId == B);
            Assert.Null(PackingPlan.ForRun(p, at).Allocate(bins, manual ? new Dictionary<string, int> { ["u|a:19"] = bins } : null, out var parts));
            var command = new InventoryCommand(Guid.NewGuid().ToString("N"), InventoryCommandKind.Dump, 8000, at, "Test packing",
                [.. parts.GroupBy(x => x.Signature).Select(g => new InventoryCommandLine(new(p.Identity, p.Location, p.Watermark.Fingerprint, []),
                    g.Sum(x => x.Quantity), g.Key, Packing: new(manual, bins, [.. g])))]);
            var result = await f.Execute(command);
            Assert.True(result.Status == InventoryCommandStatus.Committed, result.Detail);
        }
        if (protectLater) await Record(17, 19, true);
        await Record(10, 80);
        if (!protectLater) await Record(17, 19);
        var movements = await db.TreatmentLineageMovements.Where(m => m.BinsRunEntryId != null).ToListAsync();
        Assert.Equal(44, movements.Where(m => m.ReceiptId == 990).Sum(m => m.BinCount));
        Assert.Equal(44, movements.Where(m => m.ReceiptId == 986).Sum(m => m.BinCount));
        Assert.Equal(11, movements.Where(m => m.ReceiptId == 950).Sum(m => m.BinCount));
        Assert.Equal(2, await db.ActualRunRevisions.CountAsync());
        Assert.False(await db.BinsRunEntries.AnyAsync(b => b.IsReversed));
        Assert.Equal(protectLater, await db.BinsRunEntries.AnyAsync(b => b.TreatmentSummarySnapshot!.StartsWith("Manual")));
        if (protectLater)
        {
            var first = await db.ActualRuns.AsNoTracking().SingleAsync(r => r.RunAt == Packed.AddDays(8));
            var cancel = new InventoryCommand(Guid.NewGuid().ToString("N"), InventoryCommandKind.CancelRun, 8000,
                DateTimeOffset.UtcNow, "Keep manual choice", [], PhysicalParentId: first.Id, ExpectedParentVersion: first.ConcurrencyVersion);
            Assert.Equal(InventoryCommandStatus.Committed, (await f.Execute(cancel)).Status);
            Assert.Equal(3, await db.ActualRunRevisions.CountAsync());
            Assert.Empty(await db.Set<CropQc.Data.Exceptions.ExceptionEvent>().ToArrayAsync());
            var active = await db.BinsRunEntries.AsNoTracking().SingleAsync(b => !b.IsReversed && b.TransactionType == ActualRunTransactionTypes.Depletion);
            Assert.Equal(19, active.BinsRun);
            Assert.StartsWith("Manual", active.TreatmentSummarySnapshot);
        }
    }

    [Fact]
    public void Exact_ties_do_not_fall_back_to_enumeration_when_order_is_unproven()
    {
        var a = new PackingPortion("u", 8, Start, Start, null);
        var b = new PackingPortion("u|a:1", 9, Start, Start, null);
        PackingPlan Plan(params PackingPortion[] parts) => PackingPlan.Build(parts.Select(p =>
            new InventoryTreatmentSlice(p.Signature, "", p.Quantity, InventoryConfidence.Proven, [], [], [])), parts);
        Assert.Equal(PackingPlan.Unordered, Plan(a, b).Allocate(4, null, out _));
        Assert.Equal(PackingPlan.Unordered, Plan(a with { LedgerId = 1 }, b with { LedgerId = 1 }).Allocate(4, null, out _));
        Assert.Null(Plan(a with { LedgerId = 9 }, b with { LedgerId = 2 }).Allocate(4, null, out var picked));
        Assert.Equal(2L, Assert.Single(picked).LedgerId);
        Assert.Equal(PackingPlan.Unordered, Plan(a with { First = Start.AddHours(-1), ReceiptId = 1 },
            b with { ReceiptId = 2 }).Allocate(4, null, out _));
    }

    internal static async Task Seed(CropQcDbContext db, bool december = false, bool chronology = false, bool otherRoom = false)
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
            var when = When(id, hour);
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
        long Receive(int id, int room, int qty, int hour, bool legacy = false, long? receiptKey = null)
        {
            var rid = receiptKey ?? ++sequence;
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
                ReceivedAt = When(id, hour),
                CreatedAt = When(id, hour),
                UpdatedAt = When(id, hour)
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
                CreatedAt = When(id, hour),
                UpdatedAt = When(id, hour)
            };
            db.Add(segment);
            return segment;
        }
        void Transfer(int id, int from, int to, int qty, int hour, long? receipt, TreatmentLineageSegment? source, TreatmentLineageSegment? target)
        {
            var tid = ++sequence;
            var when = When(id, hour);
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

        if (chronology)
        {
            db.GrowerLots.Add(new() { Id = C + 1, Grower = "Packing", LotNumber = Lot(C + 1) });
            foreach (var (lot, amount) in new[] { (A, 1), (C, 123), (C + 1, 157) })
            {
                var origin = Receive(lot, Room, amount, 1);
                Segment(lot, Room, amount, 1, origin);
            }
            if (otherRoom)
            {
                var origin = Receive(B, Other, 80, 1);
                Segment(B, Other, 80, 1, origin);
            }
            // Use explicit receipt keys so insertion order cannot choose the tie.
            foreach (var (receipt, appId, bins, step) in new[] { (961, 17, 24, 6), (956, 14, 24, 7),
                (950, 15, 24, 7), (986, 18, 44, 8), (990, 19, 44, 9) })
                TreatReceipt(bins, step, appId, receipt);
            await db.SaveChangesAsync();
            return;
        }
        if (december)
        {
            var late = Receive(B, Room, 300, 50);
            var recorded = Packed.AddDays(5);
            var source = db.Receipts.Local.Single(r => r.Id == late);
            source.CreatedAt = source.UpdatedAt = recorded;
            db.RoomInventoryAdjustments.Local.Single(l => l.ReceiptId == late).CreatedAt = recorded;
            var stock = Segment(B, Room, 300, 50, late);
            stock.CreatedAt = stock.UpdatedAt = recorded;
            TreatReceipt(100, 51, 201);
            await db.SaveChangesAsync();
            return;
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
        prior.Disposition = "Historical"; prior.RetiredQuantity = 0; prior.RetiredAt = When(B, 4);
        Transfer(B, Room, Other, 48, 4, one, prior, from);
        Receive(B, Other, 129, 5);
        var pool = Segment(B, Room, 177, 6);
        var hour = 6;
        foreach (var bins in new[] { 84, 48, 32, 13 }) Transfer(B, Other, Room, bins, hour++, null, from, pool);
        long app = 200;
        foreach (var bins in new[] { 18, 20, 28, 20, 12 })
            TreatReceipt(bins, ++hour, ++app);
        void TreatReceipt(int bins, int hour, long app, long? key = null)
        {
            var receipt = Receive(B, Room, bins, hour, receiptKey: key);
            var signature = $"u|a:{app}";
            var when = When(B, hour).AddMinutes(5);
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
