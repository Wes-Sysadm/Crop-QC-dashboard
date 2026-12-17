using System.Net;
using CropQc.Data;
using CropQc.Data.Inventory;
using CropQc.Shared.Inventory;
using CropQc.Web.Services;
using Microsoft.EntityFrameworkCore;
using static CropQc.Api.Tests.InventoryCommandTests;

namespace CropQc.Api.Tests;

public sealed partial class HistoricalReceiptReconciliationTests
{
    [InventoryPostgresTheory]
    [InlineData("orphan ledger")]
    [InlineData("orphan movement")]
    [InlineData("missing audit")]
    public async Task Both_conservation_reports_reject_orphan_or_unaudited_reconciliations(string fault)
    {
        await using var f = await Fixture.Create();
        await using var db = f.CreateDbContext();
        if (fault == "missing audit")
        {
            var executor = new InventoryCommandExecutor(new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection));
            Assert.Equal(InventoryCommandStatus.Committed, (await executor.ExecuteAsync(await Reconciliation(f))).Status);
            db.AuditLogs.RemoveRange(await db.AuditLogs.Where(a => a.Action == "CanonicalReceiptFacilityCustody").ToArrayAsync());
        }
        else if (fault == "orphan ledger")
        {
            var row = await db.RoomInventoryAdjustments.AsNoTracking().SingleAsync();
            row.Id = 0; row.AdjustmentType = ReceiptFacilityCustodyProof.Place; row.InventoryOperationKey = "synthetic-orphan";
            db.RoomInventoryAdjustments.Add(row);
        }
        else db.TreatmentLineageMovements.Add(new()
        {
            OperationKey = "synthetic-orphan",
            MovementType = ReceiptFacilityCustodyProof.Place,
            IdentityKey = "unknown",
            TreatmentStateSnapshot = "Untreated",
            TreatmentSignatureSnapshot = "u",
            BinCount = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            OccurredAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var before = await f.Snapshot();
        Assert.NotEmpty((await ReceiptCompensationConservationTests.Report(db)).InvalidRoomReconciliations);
        using var sql = await ReceiptCompensationConservationTests.SqlReport(f.Connection);
        Assert.False(sql.RootElement.GetProperty("room_reconciliations_ready").GetBoolean());
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresTheory]
    [InlineData("Hold", "journal")]
    [InlineData("Place", "audit")]
    [InlineData("QuantityPosting", "hash")]
    [InlineData("Place", "movement")]
    public async Task Readiness_rejects_incomplete_reconciliation_evidence(string mode, string fault)
    {
        await using var f = await Fixture.Create();
        if (mode == "QuantityPosting") await SeedMispostedReduction(f);
        var executor = new InventoryCommandExecutor(new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection));
        if (mode == "Place") Assert.Equal(InventoryCommandStatus.Committed, (await executor.ExecuteAsync(await Reconciliation(f))).Status);
        var command = await Reconciliation(f, mode);
        Assert.Equal(InventoryCommandStatus.Committed, (await executor.ExecuteAsync(command)).Status);
        await using var db = f.CreateDbContext();
        Assert.DoesNotContain((await CanonicalReceiptOverrideReadinessTests.Readiness(db)).Issues, i => i.BlocksDeployment);
        var before = await f.Snapshot();
        // Corrupt detached copies only; the canonical writer must keep rejecting
        // edits to the actual committed PostgreSQL evidence.
        var parent = await db.ReceiptInventoryOverrides.AsNoTracking().SingleAsync(p => p.OperationKey == command.OperationKey);
        var journal = await db.InventoryCommands.AsNoTracking().SingleAsync(c => c.OperationKey == command.OperationKey);
        var legs = await db.RoomInventoryAdjustments.AsNoTracking().Where(l => l.ReceiptInventoryOverrideId == parent.Id).ToArrayAsync();
        var moves = await db.TreatmentLineageMovements.AsNoTracking().Where(m => m.OperationKey.StartsWith(command.OperationKey + ":")).ToArrayAsync();
        var audits = await db.AuditLogs.AsNoTracking().Where(a => a.EntityKey == parent.Id.ToString()).ToArrayAsync();
        switch (fault)
        {
            case "journal": journal = null; break;
            case "hash": journal.IntentHash = "invalid"; break;
            case "audit": audits = []; break;
            case "movement": Assert.Single(moves).BinCount++; break;
        }
        await using var damaged = new CropQcDbContext(new DbContextOptionsBuilder<CropQcDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        damaged.AddRange(moves); damaged.AddRange(audits);
        await damaged.SaveChangesAsync();
        Assert.NotNull(await ReceiptRoomReconciliationReadiness.VerifyAsync(damaged, parent, legs, journal, default));
        Assert.False(damaged.ChangeTracker.HasChanges());
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresTheory]
    [InlineData("missing audit")]
    [InlineData("bad snapshot")]
    [InlineData("wrong transfer quantity")]
    [InlineData("wrong transfer destination")]
    [InlineData("unknown treatment")]
    [InlineData("unsupported origin")]
    public async Task Incomplete_historical_evidence_never_offers_posting_reconciliation(string fault)
    {
        await using var f = await Fixture.Create(); await SeedMispostedReduction(f);
        await using var db = f.CreateDbContext();
        switch (fault)
        {
            case "missing audit": db.AuditLogs.RemoveRange(await db.AuditLogs.ToArrayAsync()); break;
            case "bad snapshot": (await db.ReceiptInventoryOverrides.SingleAsync()).BeforeReceiptSnapshotJson = "{}"; break;
            case "wrong transfer quantity": (await db.RoomTransfers.SingleAsync()).BinCount--; break;
            case "wrong transfer destination": (await db.RoomTransfers.SingleAsync()).DestinationRoomId = 9002; break;
            case "unknown treatment":
                var movement = await db.TreatmentLineageMovements.SingleAsync();
                movement.TreatmentStateSnapshot = "Unknown"; movement.TreatmentSignatureSnapshot = "x"; break;
            case "unsupported origin": (await db.RoomInventoryAdjustments.SingleAsync(l => l.AdjustmentType == "ReceiptAdd")).ReceiptId = null; break;
        }
        await db.SaveChangesAsync(); var before = await f.Snapshot();
        Assert.Null(await HistoricalReceiptRoomEvidence.ReadAsync(db, 100000, default));
        Assert.Equal(before, await f.Snapshot());
    }

    internal static async Task<InventoryCommand> Reconciliation(Fixture f, string mode = "Hold", string evidence = "Documented current facility custody")
    {
        await using var db = f.CreateDbContext();
        var state = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        var plan = mode == "QuantityPosting" ? await HistoricalReceiptRoomEvidence.ReadAsync(db, 100000, default) : null;
        return new(Guid.NewGuid().ToString("N"), InventoryCommandKind.ReconcileReceiptRoom, 8000, DateTimeOffset.UtcNow,
            "Reviewed historical receipt evidence", [], RoomReconciliation: new(100000, state.Receipt.ConcurrencyVersion, state.Fingerprint,
                mode, evidence, mode == "Hold" ? 9002 : null, mode == "Place" ? new(9001, 9003) : null, plan?.Fingerprint));
    }

    [InventoryPostgresTheory]
    [InlineData("Hold", "Movement")]
    [InlineData("Hold", "BeforeCommit")]
    [InlineData("QuantityPosting", "Movement")]
    [InlineData("QuantityPosting", "BeforeCommit")]
    public async Task Failures_roll_back_reconciliation_receipt_custody_ledger_and_history(string mode, string stage)
    {
        await using var f = await Fixture.Create(); if (mode == "QuantityPosting") await SeedMispostedReduction(f);
        var command = await Reconciliation(f, mode); var before = await f.Snapshot();
        var executor = new InventoryCommandExecutor(new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection),
            new Observer((at, _) => at == stage ? Task.FromException(new InvalidOperationException("Synthetic rollback injection")) : Task.CompletedTask));
        Assert.NotEqual(InventoryCommandStatus.Committed, (await executor.ExecuteAsync(command)).Status);
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task Concurrent_hold_requests_cannot_duplicate_custody_and_conflicting_retries_fail()
    {
        await using var f = await Fixture.Create(); var first = await Reconciliation(f);
        var second = first with { OperationKey = Guid.NewGuid().ToString("N") };
        var executor = new InventoryCommandExecutor(new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection));
        var results = await Task.WhenAll(executor.ExecuteAsync(first), executor.ExecuteAsync(second));
        Assert.Single(results, r => r.Status == InventoryCommandStatus.Committed);
        Assert.All(results.Where(r => r.Status != InventoryCommandStatus.Committed), r =>
            Assert.Contains(r.Status, new[] { InventoryCommandStatus.Stale, InventoryCommandStatus.RetryRequired, InventoryCommandStatus.Conflict }));
        var winner = results[0].Status == InventoryCommandStatus.Committed ? first : second;
        var saved = await f.Snapshot();
        Assert.Equal(InventoryCommandStatus.Replayed, (await executor.ExecuteAsync(winner)).Status);
        Assert.Equal(InventoryCommandStatus.Conflict, (await executor.ExecuteAsync(winner with { Reason = "Different intent" })).Status);
        Assert.Equal(saved, await f.Snapshot());
        await using var db = f.CreateDbContext(); Assert.Single(await db.ReceiptFacilityCustodies.ToArrayAsync());
        Assert.Equal(19, (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!.CustodyQuantity);
    }

    [InventoryPostgresFact]
    public async Task Missing_admin_evidence_and_invalid_or_sealed_locations_fail_without_writes()
    {
        await using (var f = await Fixture.Create(receiptAdmin: false))
        {
            var command = await Reconciliation(f); var before = await f.Snapshot();
            Assert.Equal(InventoryCommandStatus.Blocked, (await f.Execute(command)).Status); Assert.Equal(before, await f.Snapshot());
        }
        await using var allowed = await Fixture.Create();
        foreach (var evidence in new[] { "", " ", new string('x', 2001) })
        {
            var before = await allowed.Snapshot();
            Assert.Equal(InventoryCommandStatus.Blocked, (await allowed.Execute(await Reconciliation(allowed, evidence: evidence))).Status);
            Assert.Equal(before, await allowed.Snapshot());
        }
        await using (var db = allowed.CreateDbContext())
        { (await db.Rooms.SingleAsync(r => r.Id == 9002)).IsSealed = true; await db.SaveChangesAsync(); }
        var sealedState = await allowed.Snapshot();
        Assert.Equal(InventoryCommandStatus.Blocked, (await allowed.Execute(await Reconciliation(allowed))).Status);
        Assert.Equal(sealedState, await allowed.Snapshot());
        Assert.Equal(InventoryCommandStatus.Blocked, (await allowed.Execute(await Reconciliation(allowed, "Place"))).Status);
        Assert.Equal(sealedState, await allowed.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task Existing_edit_form_holds_and_places_facility_inventory_without_changing_receipt_quantity()
    {
        await using var f = await Fixture.Create();
        await using (var seed = f.CreateDbContext())
        { (await seed.Users.SingleAsync(u => u.Id == 8000)).Email = ApplicationAreas.OwnerEmail; await seed.SaveChangesAsync(); }
        await using var host = new ReceiptLocationHttpTests.ReceiptHost(f.Connection);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        var form = ReceiptCorrectionRenderedForm.Read(await client.GetStringAsync("/Receipts/100000/Edit"));
        Assert.Equal("", form["RoomReconciliationMode"]);
        form["RoomReconciliationMode"] = "Hold";
        form["CorrectionSourceRoomId"] = "9002";
        form["RoomReconciliationEvidence"] = "Room-map review cannot establish the room; facility inventory confirmed";
        form["Reason"] = "Record unresolved room custody";
        var hold = await client.PostAsync("/Receipts/100000/Edit", new FormUrlEncodedContent(form));
        Assert.True(hold.StatusCode == HttpStatusCode.Redirect, await hold.Content.ReadAsStringAsync());
        var html = await client.GetStringAsync("/Receipts/100000/Edit");
        Assert.Contains("Facility held, room unresolved:", html);
        form = ReceiptCorrectionRenderedForm.Read(html);
        form["RoomReconciliationMode"] = "Place";
        form["RoomId"] = "9003";
        form.Remove("CorrectionSourceRoomId");
        form["RoomReconciliationEvidence"] = "Current room-map and physical placement confirmed";
        form["Reason"] = "Assign proven facility stock to its room";
        var place = await client.PostAsync("/Receipts/100000/Edit", new FormUrlEncodedContent(form));
        Assert.True(place.StatusCode == HttpStatusCode.Redirect, await place.Content.ReadAsStringAsync());
        Assert.Equal(0, await f.Physical()); Assert.Equal(19, await f.Physical(9003));
        await using var db = f.CreateDbContext();
        Assert.Equal(19, (await db.Receipts.SingleAsync(r => r.Id == 100000)).BinCount);
        Assert.Single(await db.RoomInventoryAdjustments.Where(l => l.AdjustmentType == "ReceiptAdd").ToArrayAsync());
    }

    [InventoryPostgresFact]
    public async Task Existing_edit_save_exposes_exact_conflict_and_executes_only_the_selected_reconciliation()
    {
        await using var f = await Fixture.Create(); await SeedMispostedReduction(f);
        await using (var seed = f.CreateDbContext())
        { (await seed.Users.SingleAsync(u => u.Id == 8000)).Email = ApplicationAreas.OwnerEmail; await seed.SaveChangesAsync(); }
        await using var host = new ReceiptLocationHttpTests.ReceiptHost(f.Connection);
        using var client = host.CreateClient(new() { AllowAutoRedirect = false });
        var html = await client.GetStringAsync("/Receipts/100000/Edit");
        Assert.Contains("11 facility bins", html); Assert.Contains("Reconcile quantity posting", html);
        Assert.Contains("do not interpret as consumed", html);
        var form = ReceiptCorrectionRenderedForm.Read(html);
        form["RoomReconciliationMode"] = "QuantityPosting";
        form["RoomReconciliationEvidence"] = "Documented receipt and final room transaction";
        form["Reason"] = "Correct the prior reduction posting";
        var before = await f.Snapshot();
        var combined = new Dictionary<string, string>(form) { ["BinCount"] = "10" };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/Receipts/100000/Edit", new FormUrlEncodedContent(combined))).StatusCode);
        Assert.Equal(before, await f.Snapshot());
        var response = await client.PostAsync("/Receipts/100000/Edit", new FormUrlEncodedContent(form));
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await f.Physical()); Assert.Equal(11, await f.Physical(9003));
        var after = await f.Snapshot();
        Assert.Equal(HttpStatusCode.Redirect, (await client.PostAsync("/Receipts/100000/Edit", new FormUrlEncodedContent(form))).StatusCode);
        Assert.Equal(after, await f.Snapshot());
    }
}
