using CropQc.Data;
using CropQc.Data.Entities;
using CropQc.Data.Exceptions;
using CropQc.Data.Inventory;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static CropQc.Api.Tests.InventoryCommandTests;

namespace CropQc.Api.Tests;

public sealed class OriginBoundIsolationTests
{
    [Fact]
    public void Recorder_registration_is_opt_in()
    {
        var defaults = new ServiceCollection().AddCanonicalInventoryCommands(true);
        Assert.DoesNotContain(defaults, x => x.ServiceType == typeof(IExceptionRecorder));
        var enabled = new ServiceCollection().AddCanonicalInventoryCommands(true, captureExceptions: true);
        Assert.Contains(enabled, x => x.ServiceType == typeof(IExceptionRecorder) && x.ImplementationType == typeof(ExceptionRecorder));
    }

    [InventoryPostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oversized_shared_history_holds_only_dependent_sources_and_mixed_commands_are_atomic(bool rowLimit)
    {
        await using var f = await Fixture.Create(2);
        await using var db = f.CreateDbContext();
        await InventoryAvailabilityDatabaseTests.SeedAsync(db, 2, 9004, 200000);
        await AddHistory(db, rowLimit);
        var before = await f.Snapshot();
        var resolver = new InventoryAvailabilityResolver(new InventoryEvidenceLoader(db));
        var preview = await resolver.ResolveAsync(new(9001, [9002, 9004]) { VerifyOrigins = true },
            new() { IncludePacking = true, AllowIndependentCohorts = true }, DateTimeOffset.UtcNow);
        Assert.Equal(4, preview.Positions.Length);
        foreach (var position in preview.Positions)
        {
            if (position.Identity.GrowerLotId is 100000 or 200000)
            {
                Assert.False(position.IsOperable);
                Assert.Equal(0, position.AvailableQuantity);
                Assert.Contains(position.Blockers, x => x.Code == InventoryBlockerCode.UnverifiedOrigin && x.Detail == "OriginBound");
            }
            else
            {
                Assert.True(position.IsOperable, string.Join(", ", position.Blockers));
                Assert.Equal(19, position.AvailableQuantity);
            }
        }
        InventoryCommand Command(params int[] lots) => new(Guid.NewGuid().ToString("N"), InventoryCommandKind.Dump,
            8000, DateTimeOffset.UtcNow, "Bound isolation", [.. lots.Select(lot =>
            {
                var p = preview.Positions.Single(x => x.Identity.GrowerLotId == lot);
                return new InventoryCommandLine(new(p.Identity, p.Location, p.Watermark.Fingerprint, []), 1, "u");
            })]);
        foreach (var command in new[] { Command(100000), Command(100001, 200000) })
        {
            var rejected = await new InventoryCommandExecutor(f, exceptions: new ExceptionRecorder(f)).ExecuteAsync(command);
            Assert.Equal(InventoryCommandStatus.Blocked, rejected.Status);
            Assert.Equal("OriginBound", rejected.OriginIssueCode);
            Assert.Contains(rowLimit ? "row bound" : "32-step", rejected.Detail);
        }
        // Neither reads nor a bound without a proven ledger root should invent a parent.
        Assert.Empty(await db.Set<OperationalException>().ToArrayAsync());
        Assert.Equal(before, await f.Snapshot());
        var saved = await f.Execute(Command(100001, 200001));
        Assert.True(saved.Status == InventoryCommandStatus.Committed, saved.Detail);
        Assert.Equal(37, await f.Physical());
        Assert.Equal(37, await f.Physical(9004));
    }

    private static async Task AddHistory(CropQcDbContext db, bool rowLimit)
    {
        // Separate historical room. A multi-lot run connects one source in each selected room.
        // Other runs form a chain through overlapping grower lots.
        var at = InventoryEvidenceCorpus.Start;
        var template = await db.RoomInventoryAdjustments.AsNoTracking().FirstAsync();
        var prior = 100000;
        for (var i = 0; i < (rowLimit ? 1 : 20); i++)
        {
            var next = i == 0 ? 200000 : 300000 + i;
            if (i != 0) db.GrowerLots.Add(new() { Id = next, Grower = "Corpus", LotNumber = $"CORPUS-{next}" });
            var run = new ActualRun { Id = 800 + i, RunAt = at, CreatedAt = at, Status = "Active" };
            db.ActualRuns.Add(run);
            foreach (var lot in new[] { prior, next })
            {
                var debit = (RoomInventoryAdjustment)db.Entry(template).CurrentValues.ToObject();
                debit.Id = 500000 + i * 2 + (lot == prior ? 0 : 1);
                debit.ReceiptId = null;
                debit.RoomId = 9003;
                debit.GrowerLotId = lot;
                debit.LotNumber = $"CORPUS-{lot}";
                debit.ActualRunId = run.Id;
                debit.AdjustmentType = "BinsRun";
                debit.ChangeAmount = -1;
                debit.NewBinCount = 0;
                db.Add(debit);
            }
            prior = next;
        }
        await db.SaveChangesAsync();
        if (!rowLimit) return;
        // Exercise the real cap on expanded evidence, without overflowing the initial room read.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "RoomInventoryAdjustments"
                ("Id","WarehouseId","RoomId","CropYear","GrowerLotId","FruitProfileId","GrowerName","LotNumber",
                 "AdjustmentType","AdjustmentAt","CreatedAt","ChangeAmount","NewBinCount","InventoryInvariantVersion")
            SELECT 600000 + n, 9001, 9003, 2026, 100000, 9004, 'Corpus', 'CORPUS-100000',
                   'ReceiptEdit', {at}, {at}, 0, 0, 0
            FROM generate_series(1, {InventoryEvidenceLoader.MaximumEvidenceRowsPerTable}) AS n
            """);
    }
}
