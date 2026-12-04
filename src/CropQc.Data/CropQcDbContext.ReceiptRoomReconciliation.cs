using CropQc.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Data;

public sealed partial class CropQcDbContext
{
    public DbSet<ReceiptRoomQuantityReconciliation> ReceiptRoomQuantityReconciliations => Set<ReceiptRoomQuantityReconciliation>();
    public DbSet<ReceiptFacilityCustody> ReceiptFacilityCustodies => Set<ReceiptFacilityCustody>();
    public DbSet<ReceiptFacilityPlacement> ReceiptFacilityPlacements => Set<ReceiptFacilityPlacement>();

    private static void ConfigureReceiptRoomReconciliation(ModelBuilder model)
    {
        model.Entity<ReceiptRoomQuantityReconciliation>(e =>
        {
            e.HasOne(x => x.Override).WithOne().HasForeignKey<ReceiptRoomQuantityReconciliation>(x => x.Id).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.OriginalAdjustment).WithMany().HasForeignKey(x => x.OriginalAdjustmentId).HasConstraintName("FK_ReceiptRoomReconciliation_Original").OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.CompensationAdjustment).WithMany().HasForeignKey(x => x.CompensationAdjustmentId).HasConstraintName("FK_ReceiptRoomReconciliation_Compensation").OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.AppliedAdjustment).WithMany().HasForeignKey(x => x.AppliedAdjustmentId).HasConstraintName("FK_ReceiptRoomReconciliation_Applied").OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.OriginalAdjustmentId).IsUnique();
            e.HasIndex(x => x.CompensationAdjustmentId).IsUnique();
            e.HasIndex(x => x.AppliedAdjustmentId).IsUnique();
            e.Property(x => x.Evidence).HasMaxLength(2000);
        });
        model.Entity<ReceiptFacilityCustody>(e =>
        {
            e.HasOne(x => x.Override).WithMany().HasForeignKey(x => x.OverrideId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.InventoryAdjustment).WithMany().HasForeignKey(x => x.InventoryAdjustmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Movement).WithMany().HasForeignKey(x => x.MovementId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.InventoryAdjustmentId).IsUnique(); e.HasIndex(x => x.MovementId).IsUnique();
            e.Property(x => x.Evidence).HasMaxLength(2000);
        });
        model.Entity<ReceiptFacilityPlacement>(e =>
        {
            e.HasOne(x => x.Custody).WithMany(x => x.Placements).HasForeignKey(x => x.CustodyId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Override).WithMany().HasForeignKey(x => x.OverrideId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.InventoryAdjustment).WithMany().HasForeignKey(x => x.InventoryAdjustmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.Movement).WithMany().HasForeignKey(x => x.MovementId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.InventoryAdjustmentId).IsUnique(); e.HasIndex(x => x.MovementId).IsUnique();
            e.HasIndex(x => new { x.CustodyId, x.OverrideId }).IsUnique();
            e.Property(x => x.Evidence).HasMaxLength(2000);
        });
    }
}
