using CropQc.Data.Inventory;
using CropQc.Shared.Inventory;
using CropQc.Web.Services;
using Microsoft.EntityFrameworkCore;
using static CropQc.Api.Tests.InventoryCommandTests;

namespace CropQc.Api.Tests;

public sealed partial class HistoricalReceiptReconciliationTests
{
    [InventoryPostgresTheory]
    [InlineData("QuantityPosting", false)]
    [InlineData("Place", false)]
    [InlineData("QuantityPosting", true)]
    [InlineData("Place", true)]
    public async Task Packing_after_reconciliation_preserves_placement_and_restores_corrected_stock(string mode, bool correctIdentity)
    {
        await using var f = await Fixture.Create();
        var factory = new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection);
        await using var db = factory.CreateDbContext();
        var executor = new InventoryCommandExecutor(factory);
        if (mode == "QuantityPosting") await SeedMispostedReduction(f);
        else
        {
            var held = await executor.ExecuteAsync(await Reconciliation(f));
            Assert.True(held.Status == InventoryCommandStatus.Committed, held.Detail);
            Assert.Equal(0, await f.Physical());
        }
        var beforeCorrection = DateTimeOffset.UtcNow;
        var result = await executor.ExecuteAsync(await Reconciliation(f, mode));
        Assert.True(result.Status == InventoryCommandStatus.Committed, result.Detail);
        var bins = mode == "Place" ? 19 : 11;
        if (correctIdentity)
        {
            db.GrowerLots.Add(new() { Id = 100001, Grower = "Corrected grower", LotNumber = "CORRECTED" });
            await db.SaveChangesAsync();
            var service = CanonicalReceiptCorrectionWorkflowTests.Service(db, executor);
            var form = await CanonicalReceiptCorrectionWorkflowTests.Form(db, service, 100000, bins);
            form.GrowerLotId = 100001;
            Assert.Null((await service.ApplyEditAsync(form, CanonicalReceivingWorkflowTests.Operator().HttpContext!.User, default)).Error);
        }
        async Task<InventoryAvailabilityResult> Read() => (await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db))
            .ResolveAsync(new(9001, [9003]), new() { IncludePacking = true, AllowIndependentCohorts = true }, DateTimeOffset.UtcNow))
            .Positions.Single(x => x.Identity.GrowerLotId == (correctIdentity ? 100001 : 100000));
        var initial = await Read();
        Assert.True(initial.IsOperable, string.Join(" ", initial.ReplayDiagnostics));
        Assert.Equal(bins, initial.AvailableQuantity);
        Assert.Empty(initial.ReplayDiagnostics);
        var arrival = Assert.Single(initial.Placements);
        Assert.Equal(100000, arrival.ReceiptId);
        // Reclassification proves receipt membership but is not a physical arrival.
        if (correctIdentity)
        {
            Assert.Null(arrival.First);
            Assert.Null(arrival.Last);
            Assert.Null(arrival.LedgerId);
        }
        else if (mode == "Place")
        {
            Assert.True(arrival.First >= beforeCorrection);
            Assert.NotNull(PackingPlan.ForRun(initial, beforeCorrection).Allocate(1, null, out _));
        }
        else Assert.True(arrival.First < beforeCorrection);
        var at = DateTimeOffset.UtcNow;
        Assert.Null(PackingPlan.ForRun(initial, at).Allocate(7, null, out var portions));
        var pack = new InventoryCommand(Guid.NewGuid().ToString("N"), InventoryCommandKind.Dump, 8000, at,
            "Pack reconciled receipt", [new(new(initial.Identity, initial.Location, initial.Watermark.Fingerprint, []),
            7, "u", Packing: new(false, 7, [.. portions]))]);
        var saved = await executor.ExecuteAsync(pack);
        Assert.True(saved.Status == InventoryCommandStatus.Committed, saved.Detail);
        Assert.Equal(InventoryCommandStatus.Replayed, (await executor.ExecuteAsync(pack)).Status);
        Assert.Equal(bins - 7, (await Read()).AvailableQuantity);
        var run = await db.ActualRuns.AsNoTracking().SingleAsync();
        var cancel = new InventoryCommand(Guid.NewGuid().ToString("N"), InventoryCommandKind.CancelRun, 8000,
            DateTimeOffset.UtcNow, "Restore saved receipt allocation", [], PhysicalParentId: run.Id, ExpectedParentVersion: run.ConcurrencyVersion);
        var restored = await executor.ExecuteAsync(cancel);
        Assert.True(restored.Status == InventoryCommandStatus.Committed, restored.Detail);
        Assert.Equal(InventoryCommandStatus.Replayed, (await executor.ExecuteAsync(cancel)).Status);
        var final = await Read();
        Assert.Empty(final.ReplayDiagnostics);
        Assert.All(final.Placements, p => Assert.Equal(arrival, p with { Quantity = bins }));
        Assert.Equal(bins, final.Placements.Sum(p => p.Quantity));
        var report = await new InventoryConservationReportService(db, new CropQc.Web.Services.RoomInventoryLedgerQueryService(db), 2026).AnalyzeAsync(default);
        Assert.Equal(0, report.Global.Difference);
        Assert.Empty(report.InvalidRoomReconciliations);
    }
}
