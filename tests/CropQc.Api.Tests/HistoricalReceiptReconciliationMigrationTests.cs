using CropQc.Data.Inventory;
using CropQc.Shared.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using static CropQc.Api.Tests.InventoryCommandTests;

namespace CropQc.Api.Tests;

public sealed partial class HistoricalReceiptReconciliationTests
{
    internal static async Task<Migration> ApplyRoomReconciliationMigration(CropQc.Data.CropQcDbContext db)
    {
        // The synthetic fixture creates the latest model. Remove only its empty
        // new tables to rehearse migration from the existing application schema.
        await db.Database.ExecuteSqlRawAsync("DROP TABLE \"ReceiptFacilityPlacements\"; DROP TABLE \"ReceiptRoomQuantityReconciliations\"; DROP TABLE \"ReceiptFacilityCustodies\";");
        var migration = new CropQc.Data.Migrations.HistoricalReceiptRoomReconciliation { ActiveProvider = "Npgsql.EntityFrameworkCore.PostgreSQL" };
        var generator = db.GetService<IMigrationsSqlGenerator>();
        foreach (var command in generator.Generate(migration.UpOperations, db.Model)) await db.Database.ExecuteSqlRawAsync(command.CommandText);
        return migration;
    }

    [InventoryPostgresFact]
    public async Task Additive_migration_preserves_existing_rows_and_fences_incompatible_writers_and_destructive_downgrade()
    {
        await using var f = await Fixture.Create(); await using var db = f.CreateDbContext();
        var before = await f.Snapshot();
        var migration = await ApplyRoomReconciliationMigration(db);
        var generator = db.GetService<IMigrationsSqlGenerator>();
        Assert.Equal(before, await f.Snapshot());
        var held = await f.Execute(await Reconciliation(f));
        Assert.True(held.Status == InventoryCommandStatus.Committed, held.Detail);
        var saved = await f.Snapshot();
        await using (var oldWriter = new NpgsqlConnection(f.Connection))
        {
            await oldWriter.OpenAsync();
            await using var write = new NpgsqlCommand("UPDATE \"RoomInventoryAdjustments\" SET \"Reason\"=\"Reason\" WHERE \"Id\"=100000", oldWriter);
            var error = await Assert.ThrowsAsync<PostgresException>(() => write.ExecuteNonQueryAsync());
            Assert.Contains("compatible canonical writer", error.MessageText);
            await using var tx = await oldWriter.BeginTransactionAsync();
            await using var marker = new NpgsqlCommand("SELECT set_config('cropqc.room_reconciliation_writer', 'historical-receipt-v1', true)", oldWriter, tx);
            await marker.ExecuteNonQueryAsync();
            await using var rewrite = new NpgsqlCommand("UPDATE \"ReceiptFacilityCustodies\" SET \"Evidence\"='rewritten'", oldWriter, tx);
            var immutable = await Assert.ThrowsAsync<PostgresException>(() => rewrite.ExecuteNonQueryAsync());
            Assert.Contains("immutable", immutable.MessageText); await tx.RollbackAsync();
        }
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                foreach (var command in generator.Generate(migration.DownOperations, db.Model)) await db.Database.ExecuteSqlRawAsync(command.CommandText);
            });
            Assert.Contains("Retain historical receipt reconciliation schema", error.MessageText); await tx.RollbackAsync();
        }
        Assert.Equal(saved, await f.Snapshot());
        var placed = await f.Execute(await Reconciliation(f, "Place"));
        Assert.True(placed.Status == InventoryCommandStatus.Committed, placed.Detail);
        Assert.Equal(19, await f.Physical(9003));
    }
}
