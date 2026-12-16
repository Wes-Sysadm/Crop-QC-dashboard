using CropQc.Data.Inventory;
using CropQc.Data.Entities;
using CropQc.Shared.Inventory;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using CropQc.Web.Services;
using RoomInventoryLedgerQueryService = CropQc.Web.Services.RoomInventoryLedgerQueryService;
using static CropQc.Api.Tests.InventoryCommandTests;

namespace CropQc.Api.Tests;

public sealed partial class HistoricalReceiptReconciliationTests
{
    [InventoryPostgresFact]
    public async Task Unresolved_room_custody_and_subsequent_placement_preserve_one_quantity_authority()
    {
        await using var f = await Fixture.Create();
        var factory = new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection);
        await using var db = factory.CreateDbContext();
        var executor = new InventoryCommandExecutor(factory);
        async Task<InventoryCommandResult> Run(string mode, int? source, InventoryCommandDestination? destination)
        {
            var state = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
            Assert.Null(state.Blocker);
            return await executor.ExecuteAsync(new(Guid.NewGuid().ToString("N"), InventoryCommandKind.ReconcileReceiptRoom,
                8000, DateTimeOffset.UtcNow, "Documented room-map reconciliation", [], RoomReconciliation:
                new(100000, state.Receipt.ConcurrencyVersion, state.Fingerprint, mode, "Facility custody confirmed; room map reviewed", source, destination)));
        }
        var held = await Run("Hold", 9002, null);
        Assert.True(held.Status == InventoryCommandStatus.Committed, held.Detail);
        var unresolved = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        Assert.Equal(0, unresolved.RoomQuantity); Assert.Equal(19, unresolved.CustodyQuantity);
        Assert.Equal(0, await f.Physical());
        var heldReport = await new InventoryConservationReportService(db, new RoomInventoryLedgerQueryService(db), 2026).AnalyzeAsync(default);
        Assert.Empty(heldReport.InvalidRoomReconciliations); Assert.Equal(19, heldReport.FacilityRoomUnresolvedBins);
        using (var sql = await ReceiptCompensationConservationTests.SqlReport(f.Connection))
        {
            Assert.True(sql.RootElement.GetProperty("room_reconciliations_ready").GetBoolean(), sql.RootElement.ToString());
            Assert.Equal(19, sql.RootElement.GetProperty("facility_room_unresolved_bins").GetInt32());
            Assert.Equal(19, sql.RootElement.GetProperty("receipt_held_bins").GetInt32());
        }
        Assert.DoesNotContain((await CanonicalReceiptOverrideReadinessTests.Readiness(db)).Issues, i => i.BlocksDeployment);
        var placed = await Run("Place", null, new(9001, 9003));
        Assert.True(placed.Status == InventoryCommandStatus.Committed, placed.Detail);
        var current = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        Assert.Null(current.Blocker); Assert.Equal(19, current.RoomQuantity); Assert.Equal(0, current.CustodyQuantity);
        Assert.Equal(19, await f.Physical(9003));
        Assert.Single(await db.RoomInventoryAdjustments.Where(l => l.AdjustmentType == "ReceiptAdd").ToArrayAsync());
        Assert.Single(await db.ReceiptFacilityCustodies.ToArrayAsync());
        Assert.Single(await db.ReceiptFacilityPlacements.ToArrayAsync());
        var report = await new InventoryConservationReportService(db, new RoomInventoryLedgerQueryService(db), 2026).AnalyzeAsync(default);
        Assert.Empty(report.InvalidRoomReconciliations); Assert.Equal(0, report.FacilityRoomUnresolvedBins);
        Assert.Equal(0, report.Global.Difference); Assert.Empty(report.UnclassifiedTypes);
        using (var sql = await ReceiptCompensationConservationTests.SqlReport(f.Connection))
        {
            Assert.True(sql.RootElement.GetProperty("room_reconciliations_ready").GetBoolean(), sql.RootElement.ToString());
            Assert.Equal(0, sql.RootElement.GetProperty("facility_room_unresolved_bins").GetInt32());
            Assert.Equal(0, sql.RootElement.GetProperty("unclassified_types").GetArrayLength());
        }
        Assert.DoesNotContain((await CanonicalReceiptOverrideReadinessTests.Readiness(db)).Issues, i => i.BlocksDeployment);
    }

    [InventoryPostgresFact]
    public async Task Misposted_reduction_is_diagnosed_from_origin_transfer_and_audited_quantity_revision()
    {
        await using var f = await Fixture.Create();
        await SeedMispostedReduction(f);
        await using var db = f.CreateDbContext();
        (await db.Rooms.SingleAsync(r => r.Id == 9003)).IsSealed = true;
        db.GrowerLots.Add(new() { Id = 100001, Grower = "Documented corrected grower", LotNumber = "CORRECTED" });
        await db.SaveChangesAsync();
        var before = await f.Snapshot();
        var plan = await HistoricalReceiptRoomEvidence.ReadAsync(db, 100000, default);
        Assert.NotNull(plan);
        Assert.Equal(11, plan.FacilityQuantity);
        Assert.Equal(8, plan.CorrectionQuantity);
        Assert.Equal(9002, plan.OriginalRoomId);
        Assert.Equal(9003, plan.CurrentRoomId);
        Assert.Equal(before, await f.Snapshot());
        var state = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        Assert.NotNull(state.Blocker); // A diagnosis alone must never grant a write.
        var factory = new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection);
        var command = new InventoryCommand(Guid.NewGuid().ToString("N"), InventoryCommandKind.ReconcileReceiptRoom,
            8000, DateTimeOffset.UtcNow, "Reconcile a documented historical room posting", [],
            RoomReconciliation: new(100000, state.Receipt.ConcurrencyVersion, state.Fingerprint, "QuantityPosting",
                "Original receipt and complete final-room transfer", ReconciliationFingerprint: plan.Fingerprint));
        var result = await new InventoryCommandExecutor(factory).ExecuteAsync(command);
        Assert.True(result.Status == InventoryCommandStatus.Committed, result.Detail);
        var reconciled = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        Assert.Null(reconciled.Blocker); Assert.Equal(11, reconciled.RoomQuantity);
        Assert.Equal(0, await f.Physical()); Assert.Equal(11, await f.Physical(9003));
        var saved = await f.Snapshot();
        Assert.Equal(InventoryCommandStatus.Replayed, (await new InventoryCommandExecutor(factory).ExecuteAsync(command)).Status);
        Assert.Equal(saved, await f.Snapshot());
        await using var enabled = factory.CreateDbContext();
        var service = CanonicalReceiptCorrectionWorkflowTests.Service(enabled, new InventoryCommandExecutor(factory));
        var form = await CanonicalReceiptCorrectionWorkflowTests.Form(enabled, service, 100000, 11);
        form.GrowerLotId = 100001;
        Assert.Null((await service.ApplyEditAsync(form, CanonicalReceivingWorkflowTests.Operator().HttpContext!.User, default)).Error);
        var corrected = (await new InventoryReceiptAvailability(enabled).ReadAsync(100000, default))!;
        Assert.Null(corrected.Blocker); Assert.Equal(11, corrected.RoomQuantity);
        Assert.Equal(100001, Assert.Single(corrected.Allocations).Position.Identity.GrowerLotId);
        var report = await new InventoryConservationReportService(enabled, new RoomInventoryLedgerQueryService(enabled), 2026).AnalyzeAsync(default);
        Assert.Empty(report.InvalidRoomReconciliations); Assert.Empty(report.UnclassifiedTypes);
        using (var sql = await ReceiptCompensationConservationTests.SqlReport(f.Connection))
        {
            Assert.True(sql.RootElement.GetProperty("room_reconciliations_ready").GetBoolean(), sql.RootElement.ToString());
            Assert.Equal(0, sql.RootElement.GetProperty("unclassified_types").GetArrayLength());
        }
        Assert.Equal(0, report.Global.Difference);
        Assert.DoesNotContain((await CanonicalReceiptOverrideReadinessTests.Readiness(enabled)).Issues, i => i.BlocksDeployment);
    }

    private static async Task SeedMispostedReduction(Fixture f)
    {
        await using var db = f.CreateDbContext();
        var receipt = await db.Receipts.SingleAsync(r => r.Id == 100000);
        var origin = await db.RoomInventoryAdjustments.SingleAsync(l => l.Id == 100000);
        var at = origin.CreatedAt.AddHours(1);
        var source = await db.TreatmentLineageSegments.SingleAsync(s => s.Id == 100000);
        var transfer = new RoomTransfer
        {
            OperationKey = "synthetic-legacy-transfer",
            SourceWarehouseId = 9001,
            DestinationWarehouseId = 9001,
            SourceRoomId = 9002,
            DestinationRoomId = 9003,
            CropYear = receipt.CropYear,
            GrowerLotId = receipt.GrowerLotId,
            FruitProfileId = receipt.FruitProfileId,
            GrowerName = receipt.GrowerName,
            LotNumber = receipt.LotCode,
            VarietyCode = source.VarietyCodeSnapshot,
            BinCount = 19,
            Reason = "Final room",
            TransferredAt = at,
            CreatedAt = at,
            CreatedByUserId = 8000
        };
        RoomInventoryAdjustment Leg(int room, int quantity, string kind, DateTimeOffset time) => new()
        {
            CropYear = receipt.CropYear,
            WarehouseId = 9001,
            RoomId = room,
            GrowerLotId = receipt.GrowerLotId,
            FruitProfileId = receipt.FruitProfileId,
            GrowerName = receipt.GrowerName,
            LotNumber = receipt.LotCode,
            VarietyCode = source.VarietyCodeSnapshot,
            ChangeAmount = quantity,
            AdjustmentType = kind,
            AdjustmentAt = time,
            CreatedAt = time,
            CreatedByUserId = 8000,
            Reason = "Synthetic historical evidence",
            InventoryInvariantVersion = 1,
            InventoryOperationKey = Guid.NewGuid().ToString("N")
        };
        var outgoing = Leg(9002, -19, "TransferOut", at); outgoing.RoomTransfer = transfer;
        var incoming = Leg(9003, 19, "TransferIn", at); incoming.RoomTransfer = transfer;
        db.RoomInventoryAdjustments.AddRange(outgoing, incoming);
        db.TreatmentLineageMovements.Add(new()
        {
            OperationKey = "synthetic-legacy-movement",
            MovementType = "Transfer",
            RoomTransfer = transfer,
            SourceSegmentId = source.Id,
            SourceRoomId = 9002,
            DestinationRoomId = 9003,
            IdentityKey = source.IdentityKey,
            TreatmentStateSnapshot = "Untreated",
            TreatmentSignatureSnapshot = "u",
            BinCount = 19,
            CreatedAt = at,
            OccurredAt = at,
            CreatedByUserId = 8000
        });
        source.CurrentBins = 0; source.ReceiptId = null;
        string Snapshot() => JsonSerializer.Serialize(new
        {
            receipt.Id,
            receipt.CropYear,
            receipt.WarehouseId,
            receipt.RoomId,
            receipt.FruitProfileId,
            receipt.GrowerLotId,
            receipt.GrowerNumber,
            receipt.LotCode,
            receipt.ReceiptType,
            receipt.ReceivedAt,
            receipt.BinCount,
            receipt.IsDeleted,
            receipt.ConcurrencyVersion
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var before = Snapshot();
        receipt.BinCount = 11; receipt.ConcurrencyVersion++; receipt.UpdatedAt = at.AddHours(1);
        var after = Snapshot();
        var revision = new ReceiptInventoryOverride
        {
            Id = Guid.NewGuid(),
            Receipt = receipt,
            ActionType = ReceiptInventoryOverrideActionTypes.QuantityCorrection,
            OldReceiptBinCount = 19,
            NewReceiptBinCount = 11,
            InventoryDelta = -8,
            CurrentInventoryBefore = 19,
            CurrentInventoryAfter = 11,
            AdministratorUserId = 8000,
            Reason = "Wrong number recorded",
            OperationKey = "synthetic-misposted-reduction",
            CreatedAt = receipt.UpdatedAt,
            BeforeReceiptSnapshotJson = before,
            AfterReceiptSnapshotJson = after,
            AffectedInventorySnapshotJson = "[]",
            ExpectedAdjustmentCount = 1,
            IsComplete = true
        };
        var debit = Leg(9002, -8, "ReceiptAdminOverride", receipt.UpdatedAt);
        debit.Receipt = receipt; debit.ReceiptInventoryOverride = revision;
        db.RoomInventoryAdjustments.Add(debit);
        db.AuditLogs.Add(new()
        {
            EntityName = "ReceiptInventoryOverride",
            EntityKey = revision.Id.ToString(),
            Action = revision.ActionType,
            UserId = 8000,
            CreatedAt = revision.CreatedAt,
            BeforeValuesJson = before,
            AfterValuesJson = JsonSerializer.Serialize(new { afterReceiptSnapshotJson = after })
        });
        await db.SaveChangesAsync();
    }

    [InventoryPostgresFact]
    public async Task Complete_legacy_transfer_recovers_exact_receipt_ancestry_without_changing_history()
    {
        await using var f = await Fixture.Create();
        var moved = await f.Execute(await f.Command(InventoryCommandKind.RoomMove, 19));
        Assert.True(moved.Status == InventoryCommandStatus.Committed, moved.Detail);
        var factory = new CanonicalActualRunWorkflowTests.EnabledFactory(f.Connection);
        await using var db = factory.CreateDbContext();
        // Synthetic historical movement retained quantity/treatment but omitted
        // ancestry. The source origin and the whole transfer remain immutable.
        await using (var seed = new NpgsqlConnection(f.Connection))
        {
            await seed.OpenAsync();
            await using var command = new NpgsqlCommand("UPDATE \"TreatmentLineageMovements\" SET \"ReceiptId\"=NULL; UPDATE \"TreatmentLineageSegments\" SET \"ReceiptId\"=NULL", seed);
            await command.ExecuteNonQueryAsync();
        }
        var before = await f.Snapshot();
        var state = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        Assert.Null(state.Blocker);
        Assert.Equal(19, state.RoomQuantity);
        Assert.Equal(9003, Assert.Single(state.Allocations).Position.Location.RoomId);
        Assert.Equal(before, await f.Snapshot());
        db.GrowerLots.Add(new() { Id = 100001, Grower = "Documented corrected grower", LotNumber = "CORRECTED" });
        await db.SaveChangesAsync();
        var service = CanonicalReceiptCorrectionWorkflowTests.Service(db, new InventoryCommandExecutor(factory));
        var form = await CanonicalReceiptCorrectionWorkflowTests.Form(db, service, 100000, 19);
        form.GrowerLotId = 100001;
        Assert.Null((await service.ApplyEditAsync(form, CanonicalReceivingWorkflowTests.Operator().HttpContext!.User, default)).Error);
        var after = (await new InventoryReceiptAvailability(db).ReadAsync(100000, default))!;
        Assert.Null(after.Blocker);
        Assert.Equal(19, after.RoomQuantity);
        Assert.Equal(100001, Assert.Single(after.Allocations).Position.Identity.GrowerLotId);
        Assert.Equal(0, await f.Physical());
        Assert.Equal(19, await f.Physical(9003));
    }
}
