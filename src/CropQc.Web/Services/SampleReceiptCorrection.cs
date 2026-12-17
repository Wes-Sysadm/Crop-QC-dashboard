using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CropQc.Data;
using CropQc.Data.Entities;
using CropQc.Data.Inventory;
using CropQc.Shared.Time;
using CropQc.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace CropQc.Web.Services;

public sealed class ReceiptEditRequirement : IAuthorizationRequirement { }

public sealed class ReceiptEditAuthorization(SampleReceiptCorrection samples) : AuthorizationHandler<ReceiptEditRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ReceiptEditRequirement requirement)
    {
        if (context.Resource is HttpContext http && long.TryParse(http.Request.RouteValues["id"]?.ToString(), out var id)
            && await samples.CanOpenAsync(id, context.User, http.RequestAborted))
            context.Succeed(requirement);
    }
}

/// <summary>Receipt-backed QC only. No inventory command capability or sample recreation.</summary>
public sealed class SampleReceiptCorrection(CropQcDbContext db, IUserAccessService access, IBusinessTimeService time,
    IReviewedGrowerLotPolicy? reviewed = null)
{
    private const string AuditEntity = "SampleReceiptCorrection";
    private const string Conflict = "This sample or submission changed. Reload the receipt and review the correction.";

    public static bool IsSample(string? type) => type is "Lot sample" or "Door sample";

    public async Task<bool> CanOpenAsync(long id, ClaimsPrincipal principal, CancellationToken ct)
    {
        var receipt = await db.Receipts.AsNoTracking().Include(x => x.Warehouse)
            .SingleOrDefaultAsync(x => x.Id == id && !x.IsDeleted, ct);
        if (!IsSample(receipt?.ReceiptType))
            return await access.HasAccessAsync(principal, ApplicationAreas.Receipts, PageAccessLevel.Admin, ct);
        return await AuthorizedActorAsync(receipt!, principal, ct) != null;
    }

    private async Task<User?> AuthorizedActorAsync(Receipt receipt, ClaimsPrincipal principal, CancellationToken ct)
    {
        // Edit aliases Create on an individual area. Only the separate receipt-edit
        // grant can elevate a Receipts viewer without granting physical receipt edits.
        if (!await access.HasAccessAsync(principal, ApplicationAreas.Receipts, PageAccessLevel.Admin, ct)
            && !(await access.HasAccessAsync(principal, ApplicationAreas.Receipts, PageAccessLevel.View, ct)
                && await access.HasAccessAsync(principal, ApplicationAreas.ReceiptEdit, PageAccessLevel.Edit, ct)))
            return null;
        var email = principal.FindFirstValue(ClaimTypes.Email)?.Trim().ToLowerInvariant();
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.IsActive && x.Email == email, ct);
        var code = receipt.Warehouse.Code;
        return user?.EmploymentFacility switch
        {
            EmploymentFacilities.Shared => user,
            EmploymentFacilities.Ebs when TransferCustodyGroups.ContainsWarehouse(TransferCustodyGroups.Ebs, code) => user,
            EmploymentFacilities.Wp when TransferCustodyGroups.ContainsWarehouse(TransferCustodyGroups.WpDh, code) => user,
            _ => null
        };
    }

    public async Task<ReceiptInventoryOverrideResult> SaveAsync(AdminReceiptInventoryOverrideForm form, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(form.Reason) || form.Reason.Length > 1000)
            return new(null, "Enter a correction reason of up to 1000 characters.");
        if (!Guid.TryParseExact(form.OperationKey, "N", out var key))
            return new(null, "Reload the sample to obtain a valid submission key.");
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // Serialize same-key submissions across receipts. The receipt row lock
            // also orders different-key revisions and FK-backed custody inserts.
            if (db.Database.IsNpgsql())
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({BitConverter.ToInt64(key.ToByteArray())})", ct);
            var query = db.Database.IsNpgsql()
                ? db.Receipts.FromSqlInterpolated($"SELECT * FROM \"Receipts\" WHERE \"Id\" = {form.Id} FOR UPDATE")
                : db.Receipts.AsQueryable();
            var receipt = await query.Include(x => x.Warehouse).Include(x => x.FruitProfile)
                .SingleOrDefaultAsync(x => x.Id == form.Id && !x.IsDeleted, ct);
            if (receipt == null || !IsSample(receipt.ReceiptType) || receipt.IsTransferReceipt || receipt.TransferCompletedAt != null)
                return new(null, "Only ordinary Lot and Door Samples can use this correction.");
            var actor = await AuthorizedActorAsync(receipt, principal, ct);
            if (actor == null) return new(null, "You do not have sample edit access for this facility.");
            var operation = key.ToString("N");
            var intent = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(form)));
            var previous = await db.AuditLogs.AsNoTracking().SingleOrDefaultAsync(x => x.EntityName == AuditEntity && x.EntityKey == operation, ct);
            if (previous != null)
            {
                using var saved = JsonDocument.Parse(previous.AfterValuesJson!);
                return previous.UserId == actor.Id && saved.RootElement.GetProperty("Intent").GetString() == intent
                    ? new(null, null, WasIdempotent: true) : new(null, Conflict, true);
            }
            if (form.ReceiptVersion != receipt.ConcurrencyVersion) return new(null, Conflict, true);
            if (form.ReceiptType != receipt.ReceiptType || form.IsTransferReceipt || form.WarehouseId != receipt.WarehouseId
                || form.CompuTechReceiptId != receipt.CompuTechReceiptId || form.CropYear != receipt.CropYear
                || !ReceiptInventoryOverrideService.MatchesCorrectionTime(time, form.ReceivedAt, receipt.ReceivedAt)
                || form.CorrectionSourceRoomId != null || form.TrueUpAllocations.Count != 0 || form.ConfirmAdditionalBinsUntreated
                || form.ConfirmAdditionalStockPresent || !string.IsNullOrEmpty(form.AdditionalStockTarget)
                || !string.IsNullOrEmpty(form.ExpectedInventoryStateToken) || form.AcknowledgeNegativeInventory)
                return new(null, "Keep the sample type, reference, warehouse, year and time unchanged. Remove inventory instructions.");
            if (await HasPhysicalEvidenceAsync(receipt.Id, ct))
                return new(null, "This sample has inventory or custody records. Ask a Receipts administrator to reconcile those links before correcting it.");
            var samples = await db.QcSamples.AsNoTracking().Where(x => x.ReceiptId == receipt.Id)
                .Select(x => new { x.Id, x.SampleType.Name, x.CanonicalOrchardBlockId, x.FieldSampleFruitProfileId }).OrderBy(x => x.Id).ToListAsync(ct);
            if (samples.Any(x => !string.Equals(x.Name, receipt.ReceiptType, StringComparison.OrdinalIgnoreCase) || x.FieldSampleFruitProfileId != null))
                return new(null, "The linked QC sample type conflicts with this receipt. Review sample ownership before saving.");
            if ((receipt.CanonicalOrchardBlockId != null || samples.Any(x => x.CanonicalOrchardBlockId != null))
                && (form.GrowerLotId != receipt.GrowerLotId || form.FruitProfileId != receipt.FruitProfileId))
                return new(null, "Review the associated orchard block before changing this sample identity.");
            if (form.BinCount < 0 || !receipt.Warehouse.IsActive || !await db.Rooms.AnyAsync(x => x.Id == form.RoomId
                && x.IsActive && x.WarehouseId == receipt.WarehouseId, ct))
                return new(null, "Select an active room in this facility and enter a nonnegative represented bin count.");
            var lot = reviewed == null
                ? await db.GrowerLots.AsNoTracking().SingleOrDefaultAsync(x => x.Id == form.GrowerLotId && x.IsActive, ct)
                : (await reviewed.GetAlignedActiveGrowerLotsAsync(ct)).SingleOrDefault(x => x.Id == form.GrowerLotId);
            if (lot == null || lot.LotNumber != form.GrowerNumber?.Trim() || lot.Grower != form.GrowerName?.Trim()
                || !form.LotCodeOmitted && lot.LotNumber != form.LotCode?.Trim())
                return new(null, "Select a matching active Grower Lot, lot number and grower.");
            var profile = await db.FruitProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.Id == form.FruitProfileId && x.IsActive, ct);
            if (profile == null || !OrasProductDefinition.IsValid(profile)
                || profile.ProductionType != (profile.IsOrganic ? "Organic" : "Conventional"))
                return new(null, "Select an active variety with a valid production type.");

            object Snapshot(FruitProfile fruit) => new
            {
                receipt.Id,
                receipt.CompuTechReceiptId,
                receipt.ReceiptType,
                receipt.ReceivedAt,
                receipt.CropYear,
                receipt.WarehouseId,
                receipt.RoomId,
                receipt.GrowerLotId,
                receipt.GrowerNumber,
                receipt.GrowerName,
                receipt.LotCode,
                receipt.FruitProfileId,
                fruit.VarietyCode,
                fruit.ProductionType,
                fruit.IsOrganic,
                receipt.BinCount,
                receipt.ConcurrencyVersion,
                SampleIds = samples.Select(x => x.Id).ToArray()
            };
            var before = Snapshot(receipt.FruitProfile);
            receipt.GrowerLotId = lot.Id;
            receipt.GrowerNumber = receipt.LotCode = lot.LotNumber;
            receipt.GrowerName = lot.Grower;
            receipt.FruitProfileId = profile.Id;
            receipt.RoomId = form.RoomId;
            receipt.BinCount = form.BinCount;
            receipt.UpdatedAt = DateTimeOffset.UtcNow;
            receipt.ConcurrencyVersion++;
            db.AuditLogs.Add(new()
            {
                Action = "CorrectSample",
                EntityName = AuditEntity,
                EntityKey = operation,
                UserId = actor.Id,
                CreatedAt = receipt.UpdatedAt,
                SourceApplication = "Web",
                BeforeValuesJson = JsonSerializer.Serialize(before),
                AfterValuesJson = JsonSerializer.Serialize(new { Intent = intent, Reason = form.Reason.Trim(), Receipt = Snapshot(profile) })
            });
            await ReceiptEvidenceWriter.SaveAsync(db, receipt, ct);
            await transaction.CommitAsync(ct);
            return new(null, null);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || InventoryMovementConcurrency.IsConflict(ex))
        {
            db.ChangeTracker.Clear();
            return new(null, Conflict, true);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return new(null, "The sample correction could not be saved. Review the values and retry with this submission.");
        }
    }

    private Task<bool> HasPhysicalEvidenceAsync(long id, CancellationToken ct) =>
        db.Receipts.AnyAsync(r => r.Id == id && (r.RoomInventoryAdjustments.Any() || r.InventoryOverrides.Any()
            || r.InventoryLosses.Any() || r.RoomDepletions.Any() || r.VarietyLines.Any()
            || db.InterCrewTransfers.Any(x => x.ReceiptId == id || x.ReceivingReceiptId == id)
            || db.OutsideWarehouseTransfers.Any(x => x.ReceiptId == id)
            || db.ProcessorShipmentLines.Any(x => x.ReceiptId == id)
            || db.ReceiptCustodyAcknowledgments.Any(x => x.ReceiptId == id)
            || db.InventoryIdentityCorrections.Any(x => x.CorrectedReceiptId == id)
            || db.BinsRunEntries.Any(x => x.ReceiptId == id)
            || db.RoomTreatmentApplications.Any(x => x.ReceiptId == id)
            || db.RoomTreatmentApplicationSources.Any(x => x.ReceiptId == id)
            || db.TreatmentLineageSegments.Any(x => x.ReceiptId == id)
            || db.TreatmentLineageMovements.Any(x => x.ReceiptId == id)), ct);
}
