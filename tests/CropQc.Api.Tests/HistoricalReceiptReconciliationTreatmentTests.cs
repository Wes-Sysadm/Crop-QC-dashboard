using CropQc.Data.Inventory;
using CropQc.Shared.Inventory;
using CropQc.Web.Services;
using Microsoft.EntityFrameworkCore;
using static CropQc.Api.Tests.InventoryCommandTests;

namespace CropQc.Api.Tests;

public sealed partial class HistoricalReceiptReconciliationTests
{
    [InventoryPostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_identity_and_variety_follow_placement_and_transfer_without_inheriting_unrelated_treatment(bool changeVariety)
    {
        await using var f = await Fixture.Create();
        var factory = new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection);
        await using var db = factory.CreateDbContext();
        var executor = new InventoryCommandExecutor(factory);
        var chemical = await db.TreatmentChemicals.FirstAsync(c => c.IsActive && c.ApplicationLevel == "Room");
        var treated = await executor.ExecuteAsync((await f.Command(InventoryCommandKind.TreatmentAssignment, 19)) with { TreatmentChemicalId = chemical.Id });
        Assert.Equal(InventoryCommandStatus.Committed, treated.Status);
        var originalApplication = treated.Effects.Single().ParentId!.Value;
        Assert.Equal(InventoryCommandStatus.Committed, (await executor.ExecuteAsync(await Reconciliation(f))).Status);
        db.GrowerLots.Add(new() { Id = 100001, Grower = "Documented corrected grower", LotNumber = "CORRECTED" });
        await db.SaveChangesAsync();
        var targetProfile = changeVariety ? await db.FruitProfiles.Where(p => p.IsActive && p.Id != 9004
            && p.ProductionType == "Conventional" && !p.IsOrganic).Select(p => p.Id).FirstAsync() : 9004;
        var correction = CanonicalReceiptCorrectionWorkflowTests.Service(db, executor);
        var form = await CanonicalReceiptCorrectionWorkflowTests.Form(db, correction, 100000, 19);
        form.GrowerLotId = 100001; form.FruitProfileId = targetProfile;
        Assert.Null((await correction.ApplyEditAsync(form, CanonicalReceivingWorkflowTests.Operator().HttpContext!.User, default)).Error);
        var held = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        Assert.Null(held.Blocker); Assert.Equal(19, held.CustodyQuantity);
        Assert.Equal(targetProfile, Assert.Single(held.Allocations).Position.Identity.FruitProfileId);
        // An unrelated arrival in the eventual destination receives a different
        // treatment before placement. Neither application may leak to the other.
        var received = await new CanonicalReceivingService(db, executor).ReceiveAsync(Guid.NewGuid().ToString("N"), 8000, 2026,
            DateTimeOffset.UtcNow, 9001, 9003, targetProfile, 100001, "", "UNRELATED", 5, "Separate origin", default);
        Assert.Equal(InventoryCommandStatus.Committed, received.Status);
        var position = Assert.Single((await new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db)).ResolveAsync(
            new(9001, [9003]), new(), DateTimeOffset.UtcNow)).Positions);
        var otherTreatment = await executor.ExecuteAsync(new(Guid.NewGuid().ToString("N"), InventoryCommandKind.TreatmentAssignment,
            8000, DateTimeOffset.UtcNow, "Treat only the existing five destination bins",
            [new(new(position.Identity, position.Location, position.Watermark.Fingerprint, position.Watermark.Versions), 5, "u")], TreatmentChemicalId: chemical.Id));
        Assert.Equal(InventoryCommandStatus.Committed, otherTreatment.Status);
        var placement = await executor.ExecuteAsync(await Reconciliation(f, "Place"));
        Assert.True(placement.Status == InventoryCommandStatus.Committed, placement.Detail);
        var placed = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        Assert.Null(placed.Blocker); Assert.Equal(19, placed.RoomQuantity); Assert.Equal(0, placed.CustodyQuantity);
        Assert.Equal(new[] { originalApplication }, Assert.Single(placed.Allocations).Slice.ApplicationIds.ToArray());
        var unrelated = (await new InventoryReceiptAvailability(db).ReadAsync(received.Effects.Single().ParentId!.Value, default))!;
        Assert.Equal(new[] { otherTreatment.Effects.Single().ParentId!.Value }, Assert.Single(unrelated.Allocations).Slice.ApplicationIds.ToArray());
        // A later identity correction must preserve the already funded placement.
        db.GrowerLots.Add(new() { Id = 100002, Grower = "Second documented correction", LotNumber = "FINAL" });
        await db.SaveChangesAsync();
        var second = await CanonicalReceiptCorrectionWorkflowTests.Form(db, correction, 100000, 19);
        second.GrowerLotId = 100002;
        Assert.Null((await correction.ApplyEditAsync(second, CanonicalReceivingWorkflowTests.Operator().HttpContext!.User, default)).Error);
        placed = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        Assert.Null(placed.Blocker);
        var allocation = Assert.Single(placed.Allocations);
        var transfer = await executor.ExecuteAsync(new(Guid.NewGuid().ToString("N"), InventoryCommandKind.RoomMove, 8000,
            DateTimeOffset.UtcNow, "Move the proven corrected receipt allocation",
            [new(new(allocation.Position.Identity, allocation.Position.Location, allocation.Position.Watermark.Fingerprint,
                allocation.Position.Watermark.Versions), 19, allocation.Slice.Signature, new(9001, 9002))]));
        Assert.True(transfer.Status == InventoryCommandStatus.Committed, transfer.Detail);
        var final = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        Assert.Null(final.Blocker); Assert.Equal(19, final.RoomQuantity);
        Assert.Equal(new[] { originalApplication }, Assert.Single(final.Allocations).Slice.ApplicationIds.ToArray());
        Assert.Equal(19, await f.Physical()); Assert.Equal(5, await f.Physical(9003));
    }
}
