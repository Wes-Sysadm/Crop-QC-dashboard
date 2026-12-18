using System.Data;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using CropQc.Data;
using CropQc.Data.Entities;
using CropQc.Data.Inventory;
using CropQc.Shared.Time;
using CropQc.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace CropQc.Web.Services;

public interface IBinsRunService
{
    Task<BinsRunPageViewModel> GetPageAsync(BinsRunFilterForm filter, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<ActualRunDetailViewModel?> GetActualRunDetailAsync(long id, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<BinsRunProjectionViewModel> GetProjectionAsync(BinsRunProjectionRequest request, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<IReadOnlyList<RunProjectionInventorySource>> SearchPlanningInventoryAsync(string? query, int? warehouseId, int? roomId, int take, CancellationToken cancellationToken);
    Task<RunProjectionInventorySource?> GetPlanningInventoryAsync(string inventoryKey, CancellationToken cancellationToken);
    Task<string?> CreateAsync(BinsRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<string?> UpdateAsync(long id, BinsRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<string?> ReverseAsync(ReverseBinsRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<string?> CreateActualRunAsync(ActualRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<string?> UpdateActualRunAsync(long id, ActualRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<string?> CancelActualRunAsync(CancelActualRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<string?> CorrectActualRunSalesDeskAsync(CorrectActualRunSalesDeskForm form, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<ActualRunDetailCorrectionResult> CorrectActualRunDetailsAsync(CorrectActualRunDetailsForm form, ClaimsPrincipal user, CancellationToken cancellationToken);
    Task<string?> ApproveActualRunOverrideAsync(ApproveActualRunOverrideForm form, ClaimsPrincipal user, CancellationToken cancellationToken);
}

public sealed record ActualRunDetailCorrectionResult(string? Error, bool AlreadyApplied = false);

public sealed partial class BinsRunService(
    CropQcDbContext dbContext,
    IUserAccessService userAccessService,
    ILogger<BinsRunService> logger,
    IRoomInventoryLedgerQueryService? roomInventoryLedgerQueryService = null,
    IInventoryDeductionInvariantService? inventoryDeductionInvariantService = null,
    IRunExpectationService? runExpectationService = null,
    IConfiguration? configuration = null,
    ICanonicalGrowerService? canonicalGrowerService = null,
    IRoomTreatmentService? roomTreatmentService = null,
    IBusinessTimeService? businessTime = null,
    CropQc.Shared.Inventory.IInventoryCommandExecutor? canonicalCommands = null) : IBinsRunService
{
    public const string AdjustmentType = "BinsRun";
    public const string ReversalAdjustmentType = "BinsRunReversal";
    public const string SourceApplication = "CropQc.Web";
    private IRoomInventoryLedgerQueryService RoomInventoryLedger { get; } =
        roomInventoryLedgerQueryService ?? new RoomInventoryLedgerQueryService(dbContext);
    private IInventoryDeductionInvariantService InventoryInvariant { get; } =
        inventoryDeductionInvariantService
        ?? new InventoryDeductionInvariantService(dbContext, NullLogger<InventoryDeductionInvariantService>.Instance);
    private IRunExpectationService RunExpectations { get; } =
        runExpectationService
        ?? new RunExpectationService(dbContext, NullLogger<RunExpectationService>.Instance);
    private IBusinessTimeService BusinessTime { get; } = businessTime ?? new PacificBusinessTimeService(new SystemClock());
    private int AuthoritativeStartCropYear { get; } = Math.Clamp(
        configuration?.GetValue(
            "RunReporting:AuthoritativeStartCropYear",
            RunReportingService.DefaultAuthoritativeStartCropYear)
            ?? RunReportingService.DefaultAuthoritativeStartCropYear,
        2000,
        2200);

    public async Task<BinsRunPageViewModel> GetPageAsync(BinsRunFilterForm filter, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var currentEmail = user.FindFirstValue(ClaimTypes.Email)?.Trim().ToLowerInvariant();
        var currentEmployment = currentEmail is null
            ? EmploymentFacilities.Unassigned
            : await dbContext.Users.AsNoTracking()
                .Where(x => x.Email == currentEmail && x.IsActive)
                .Select(x => x.EmploymentFacility)
                .SingleOrDefaultAsync(cancellationToken) ?? EmploymentFacilities.Unassigned;
        currentEmployment = EmploymentFacilities.Normalize(currentEmployment) ?? EmploymentFacilities.Unassigned;
        var runFacilityCandidates = await dbContext.Warehouses.AsNoTracking()
            .Where(x => x.IsActive && (x.Code == EmploymentFacilities.Wp || x.Code == EmploymentFacilities.Ebs))
            .OrderBy(x => x.Code)
            .ToListAsync(cancellationToken);
        var facilityConfigurationValid = new[] { EmploymentFacilities.Wp, EmploymentFacilities.Ebs }
            .All(code => runFacilityCandidates.Count(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)) == 1);
        var runFacilities = facilityConfigurationValid ? runFacilityCandidates : [];
        var forcedFacility = currentEmployment is EmploymentFacilities.Wp or EmploymentFacilities.Ebs
            ? runFacilities.FirstOrDefault(x => x.Code == currentEmployment)
            : null;
        var canRecord = facilityConfigurationValid
            && (await userAccessService.HasAccessAsync(user, ApplicationAreas.BinsRun, PageAccessLevel.Edit, cancellationToken)
                || await userAccessService.HasAccessAsync(user, ApplicationAreas.ActualRuns, PageAccessLevel.Edit, cancellationToken));
        var canCorrectActualRuns = await userAccessService.HasAccessAsync(
            user, ApplicationAreas.ActualRuns, PageAccessLevel.Admin, cancellationToken);
        var canAdmin = await userAccessService.HasAccessAsync(user, ApplicationAreas.BinsRun, PageAccessLevel.Admin, cancellationToken)
            || canCorrectActualRuns;
        if (filter.EditActualRunId is not null)
        {
            canRecord = facilityConfigurationValid && canCorrectActualRuns;
        }
        var canTransfer = await userAccessService.HasAccessAsync(user, ApplicationAreas.RoomTransactions, PageAccessLevel.Edit, cancellationToken);
        var canTrueUp = await userAccessService.HasAccessAsync(user, ApplicationAreas.RoomTransactions, PageAccessLevel.Admin, cancellationToken);
        if (filter.EditActualRunId != null && filter.EditBinsRunEntryId != null)
            throw new InvalidOperationException("Select one run to correct.");
        var legacyEdit = dbContext.CanonicalInventoryEnabled && filter.EditBinsRunEntryId is long legacyId
            ? await dbContext.BinsRunEntries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == legacyId
                && x.ActualRunId == null && x.TransactionType == ActualRunTransactionTypes.Legacy
                && !x.IsReversed && !x.IsReconciled, cancellationToken) : null;
        var editInventoryRows = filter.EditActualRunId is long requestedRunId
            ? await dbContext.BinsRunEntries.AsNoTracking()
                .Where(x => x.ActualRunId == requestedRunId
                    && x.TransactionType == ActualRunTransactionTypes.Depletion
                    && !x.IsReversed)
                .ToListAsync(cancellationToken)
            : legacyEdit == null ? [] : new List<BinsRunEntry> { legacyEdit };
        if (editInventoryRows.Count > 0 && filter.RoomIds.Count == 0)
        {
            filter.RoomIds = editInventoryRows
                .Select(x => x.RoomId)
                .Distinct()
                .ToList();
            filter.SelectionMode = ActualRunSelectionModes.ByRoom;
            var editWarehouseIds = editInventoryRows.Select(x => x.WarehouseId).Distinct().ToList();
            if (filter.WarehouseId is null && editWarehouseIds.Count == 1)
            {
                filter.WarehouseId = editWarehouseIds[0];
            }
        }
        var selectedRoomIds = filter.RoomIds.Where(x => x > 0).Distinct().ToList();
        if (filter.RoomId is int selectedRoomId && !selectedRoomIds.Contains(selectedRoomId))
        {
            selectedRoomIds.Add(selectedRoomId);
        }
        filter.RoomIds = selectedRoomIds;

        if (filter.WarehouseId is null && selectedRoomIds.Count > 0)
        {
            var selectedWarehouseIds = await dbContext.Rooms.AsNoTracking()
                .Where(x => selectedRoomIds.Contains(x.Id))
                .Select(x => x.WarehouseId)
                .Distinct()
                .Take(2)
                .ToListAsync(cancellationToken);
            if (selectedWarehouseIds.Count == 1)
            {
                filter.WarehouseId = selectedWarehouseIds[0];
            }
        }

        var isActualSection = filter.Section.Equals("Actual", StringComparison.OrdinalIgnoreCase);
        var selectionByVariety = string.Equals(filter.SelectionMode, ActualRunSelectionModes.ByVariety, StringComparison.OrdinalIgnoreCase);
        filter.SelectionMode = selectionByVariety ? ActualRunSelectionModes.ByVariety : ActualRunSelectionModes.ByRoom;
        var actualSelectionReady = filter.WarehouseId is not null
            && (selectionByVariety ? filter.FruitProfileId is not null : selectedRoomIds.Count > 0);
        IReadOnlyList<InventorySnapshot> snapshots = isActualSection && !actualSelectionReady
            ? []
            : await GetCurrentInventorySnapshotsForRoomsAsync(
                filter.WarehouseId,
                selectionByVariety || selectedRoomIds.Count == 0 ? null : selectedRoomIds,
                selectionByVariety ? filter.FruitProfileId : null,
                cancellationToken);
        var growerResolver = await (canonicalGrowerService ?? new CanonicalGrowerService(dbContext)).LoadResolutionSetAsync(cancellationToken);
        snapshots = snapshots.Select(x => ResolveActualRunGrowerNumber(x, growerResolver))
            .Select(x => x with
            {
                Grower = growerResolver.DisplayName(x.Grower, x.GrowerNumber ?? x.Lot)
            }).ToList();
        var currentSnapshots = dbContext.CanonicalInventoryEnabled && isActualSection && editInventoryRows.Count > 0
            ? snapshots.ToList()
            : isActualSection
            ? snapshots.Where(x =>
                (editInventoryRows.Count == 0 || editInventoryRows.Any(y =>
                    y.WarehouseId == x.WarehouseId
                    && string.Equals(y.VarietyCode ?? "", x.Variety, StringComparison.OrdinalIgnoreCase)
                    && (y.FruitProfileId is null || y.FruitProfileId == x.FruitProfileId)))
                && (x.CurrentBins > 0 || editInventoryRows.Any(y =>
                    y.WarehouseId == x.WarehouseId
                    && y.RoomId == x.RoomId
                    && y.CropYear == x.CropYear
                    && string.Equals(y.LotNumber, x.Lot, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(y.VarietyCode ?? "", x.Variety, StringComparison.OrdinalIgnoreCase)
                    && (y.FruitProfileId is null || y.FruitProfileId == x.FruitProfileId)
                    && (y.GrowerLotId is null || y.GrowerLotId == x.GrowerLotId)))).ToList()
            : snapshots.Where(x => x.CurrentBins > 0).ToList();
        IReadOnlyDictionary<string, LotSampleDistribution> sampleData = isActualSection
            ? new Dictionary<string, LotSampleDistribution>(StringComparer.OrdinalIgnoreCase)
            : await GetLatestSampleDataByLotAsync(currentSnapshots, cancellationToken);
        var packingAt = filter.PackingAt ?? (filter.EditActualRunId is long editing
            ? await dbContext.ActualRuns.AsNoTracking().Where(x => x.Id == editing).Select(x => (DateTimeOffset?)x.RunAt).SingleOrDefaultAsync(cancellationToken)
            : null) ?? BusinessTime.UtcNow;
        var options = await BuildAvailableInventoryOptionsAsync(currentSnapshots, sampleData, editInventoryRows, cancellationToken, legacyEdit?.Id, packingAt);
        var selectedOption = options.FirstOrDefault(x => string.Equals(x.InventoryKey, filter.SourceKey, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault();
        var roomSummary = isActualSection || filter.RoomId is null
            ? null
            : await BuildRoomSummaryAsync(filter.RoomId.Value, currentSnapshots, sampleData, cancellationToken);

        var historyQuery = dbContext.BinsRunEntries.AsNoTracking()
            .Include(x => x.Room)
            .Include(x => x.Warehouse)
            .Include(x => x.CreatedByUser)
            .Where(x => filter.WarehouseId == null || x.WarehouseId == filter.WarehouseId)
            .Where(x => filter.RoomId == null || x.RoomId == filter.RoomId);
        if (legacyEdit != null) historyQuery = historyQuery.Where(x => x.Id == legacyEdit.Id);
        if (filter.FromDate is DateTime fromDate)
        {
            historyQuery = historyQuery.Where(x => x.RunAt >= new DateTimeOffset(fromDate.Date));
        }

        if (filter.ToDate is DateTime toDate)
        {
            historyQuery = historyQuery.Where(x => x.RunAt < new DateTimeOffset(toDate.Date.AddDays(1)));
        }

        var rooms = await dbContext.Rooms.AsNoTracking()
            .Include(x => x.Warehouse)
            .Where(x => x.IsActive && (filter.WarehouseId == null || x.WarehouseId == filter.WarehouseId))
            .OrderBy(x => x.Warehouse.Code)
            .ThenBy(x => x.SubLocation)
            .ThenBy(x => x.SortOrder)
            .ThenBy(x => x.CropQcRoomName ?? x.DisplayName ?? x.Code)
            .ToListAsync(cancellationToken);
        foreach (var room in rooms)
        {
            room.IsSealed = RoomSealState.IsEffectivelySealed(room, BusinessTime.UtcNow);
        }
        var actualRuns = await GetActualRunHistoryAsync(filter, cancellationToken);
        var editRun = filter.EditActualRunId is long editId
            ? actualRuns.SingleOrDefault(x => x.Id == editId && x.Status == ActualRunStatuses.Active)
            : null;
        var actualRunForm = new ActualRunForm
        {
            Id = editRun?.Id,
            ConcurrencyVersion = editRun?.ConcurrencyVersion ?? 0,
            RunAt = packingAt,
            RunProjectionId = editRun?.RunProjectionId,
            RunFacilityWarehouseId = editRun?.RunFacilityWarehouseId ?? forcedFacility?.Id,
            SalesDeskId = editRun?.SalesDeskId,
            Notes = editRun?.Notes,
            Lines = editRun?.Lines
                .Where(x => x.TransactionType == ActualRunTransactionTypes.Depletion && !x.IsReversed)
                .Select(x =>
                {
                    var matchingOptions = options.Where(y =>
                        y.RoomId == x.RoomId
                        && y.CropYear == x.CropYear
                        && string.Equals(y.Lot, x.Lot, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(y.Variety, x.Variety, StringComparison.OrdinalIgnoreCase)
                        && (x.FruitProfileId is null || y.FruitProfileId == x.FruitProfileId)
                        && (x.GrowerLotId is null || y.GrowerLotId == x.GrowerLotId)
                        && string.Equals(y.TreatmentSignature, x.TreatmentSignature, StringComparison.Ordinal))
                        .ToList();
                    var currentOption = ResolveTreatmentSelection(
                        matchingOptions,
                        dbContext.CanonicalInventoryEnabled ? null : x.TreatmentSegmentId,
                        x.TreatmentSignature,
                        y => y.TreatmentSegmentId,
                        y => y.TreatmentSignature);
                    return new ActualRunLineForm
                    {
                        InventoryKey = currentOption?.InventoryKey ?? x.InventoryKey,
                        TreatmentSignature = currentOption?.TreatmentSignature ?? x.TreatmentSignature,
                        TreatmentSegmentId = dbContext.CanonicalInventoryEnabled ? null : currentOption?.TreatmentSegmentId ?? x.TreatmentSegmentId,
                        BinsRun = x.BinsRun,
                        ExpectedAvailableBins = currentOption?.CurrentBins ?? 0
                    };
                })
                .ToList() ?? []
        };
        var inventorySelectionMessage = isActualSection && !facilityConfigurationValid
            ? "Run recording is unavailable because exactly one active WP warehouse and one active EBS warehouse are required."
            : !isActualSection
            ? null
            : filter.WarehouseId is null
                ? "Select a facility before loading current inventory."
                : selectionByVariety && filter.FruitProfileId is null
                    ? "Select a variety to load its positive room-lot balances across the facility."
                    : !selectionByVariety && selectedRoomIds.Count == 0
                        ? "Select one or more rooms to load their positive room-lot balances."
                        : options.Count == 0
                            ? selectionByVariety
                                ? "This variety has no positive current inventory in the selected facility."
                                : "The selected rooms have no positive current inventory."
                            : null;

        var history = await historyQuery
            .OrderByDescending(x => x.RunAt)
            .ThenByDescending(x => x.Id)
            .Take(100)
            .Select(x => new BinsRunHistoryItemViewModel
            {
                Id = x.Id,
                CanCorrectLegacy = dbContext.CanonicalInventoryEnabled && x.ActualRunId == null
                    && x.TransactionType == ActualRunTransactionTypes.Legacy && !x.IsReversed && !x.IsReconciled,
                InventoryKey = x.ReceiptId != null ? "R:" + x.ReceiptId.Value : $"A:{x.InventoryAdjustmentId}",
                WarehouseId = x.WarehouseId,
                RoomId = x.RoomId,
                Room = x.Room.CropQcRoomName ?? x.Room.DisplayName ?? x.Room.Code,
                GrowerName = x.GrowerName,
                GrowerNumber = x.GrowerNumberSnapshot ?? x.LotNumber,
                Variety = x.VarietyCode ?? "",
                Lot = x.LotNumber,
                PreviousAvailableBins = x.PreviousAvailableBins,
                BinsRun = x.BinsRun,
                NewAvailableBins = x.NewAvailableBins,
                RunAt = x.RunAt,
                CreatedBy = x.CreatedByUser == null ? "" : x.CreatedByUser.DisplayName,
                IsReversed = x.IsReversed,
                ReverseReason = x.ReverseReason,
                Notes = x.Notes
            })
            .ToListAsync(cancellationToken);
        foreach (var item in history)
        {
            item.Inventory = $"{growerResolver.DisplayName(item.GrowerName, item.GrowerNumber)} - {item.Variety} - {item.Lot}";
        }

        return new BinsRunPageViewModel
        {
            Filter = filter,
            Form = new BinsRunForm
            {
                WarehouseId = filter.WarehouseId,
                RoomId = filter.RoomId,
                InventoryKey = selectedOption?.InventoryKey ?? "",
                CanonicalFingerprint = selectedOption?.CanonicalFingerprint ?? "",
                BinsRun = legacyEdit?.BinsRun ?? 0,
                TreatmentSignature = selectedOption?.TreatmentSignature ?? "",
                TreatmentSegmentId = selectedOption?.TreatmentSegmentId,
                ExpectedAvailableBins = selectedOption?.CurrentBins ?? 0,
                RunAt = legacyEdit?.RunAt ?? DateTimeOffset.Now,
                Notes = legacyEdit?.Notes,
                RunProjectionId = filter.ProjectionId,
                RunProjectionSourceId = filter.ProjectionSourceId
            },
            ActualRunForm = actualRunForm,
            InventoryIncludesOwnRunRestoration = dbContext.CanonicalInventoryEnabled && editRun != null,
            Warehouses = await dbContext.Warehouses.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Code).ToListAsync(cancellationToken),
            Rooms = rooms,
            FruitProfiles = isActualSection
                ? await dbContext.FruitProfiles.AsNoTracking()
                    .Where(x => x.IsActive)
                    .OrderBy(x => x.Name)
                    .ThenBy(x => x.ProductionType)
                    .ToListAsync(cancellationToken)
                : [],
            RoomSummary = roomSummary,
            AvailableInventory = options,
            InventorySelectionMessage = inventorySelectionMessage,
            History = history,
            ActualRuns = actualRuns,
            PendingOverrideRequests = canAdmin
                ? await GetPendingOverrideRequestsAsync(filter, cancellationToken)
                : [],
            CanRecord = canRecord,
            CanAdmin = canAdmin,
            CanCorrectActualRuns = canCorrectActualRuns,
            CanTransfer = canTransfer,
            CanTrueUp = canTrueUp,
            CurrentEmploymentFacility = currentEmployment,
            ForcedRunFacilityWarehouseId = forcedFacility?.Id,
            ForcedRunFacilityCode = forcedFacility?.Code,
            RequiresRunFacilitySelection = currentEmployment == EmploymentFacilities.Shared,
            RunFacilityOptions = runFacilities,
            SalesDeskOptions = await dbContext.SalesDesks.AsNoTracking()
                .Where(x => x.IsActive || (editRun != null && x.Id == editRun.SalesDeskId))
                .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name)
                .Select(x => new SalesDeskOptionViewModel(x.Id, x.Name, x.IsActive, editRun != null && x.Id == editRun.SalesDeskId))
                .ToListAsync(cancellationToken),
            SelectedAvailableBins = selectedOption?.CurrentBins
        };
    }

    public async Task<ActualRunDetailViewModel?> GetActualRunDetailAsync(
        long id,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.ActualRuns, PageAccessLevel.View, cancellationToken))
        {
            throw new UnauthorizedAccessException("Actual Run View access is required.");
        }

        var run = await dbContext.ActualRuns.AsNoTracking()
            .Where(x => x.Id == id)
            .Select(x => new ActualRunDetailViewModel
            {
                Id = x.Id,
                Status = x.Status,
                RevisionNumber = x.CurrentRevisionNumber,
                RunAt = x.RunAt,
                Facility = x.RunFacilityCodeSnapshot ?? (x.RunFacilityWarehouse == null ? "Unresolved" : x.RunFacilityWarehouse.Code),
                ConcurrencyVersion = x.ConcurrencyVersion,
                SalesDeskId = x.SalesDeskId,
                SalesDesk = x.SalesDeskNameSnapshot ?? (x.SalesDesk == null ? "Unassigned" : x.SalesDesk.Name),
                CreatedBy = x.CreatedByUser == null ? "" : x.CreatedByUser.DisplayName,
                Notes = x.Notes
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (run is null) return null;
        run.CanCorrectSalesDesk = run.Facility == EmploymentFacilities.Wp
            && await userAccessService.HasAccessAsync(user, ApplicationAreas.ActualRuns, PageAccessLevel.Admin, cancellationToken);
        run.CanCorrectDetails = run.Status == ActualRunStatuses.Active
            && await userAccessService.HasAccessAsync(user, ApplicationAreas.ActualRuns, PageAccessLevel.Admin, cancellationToken);
        run.RequiresPackingReview = dbContext.CanonicalInventoryEnabled;
        run.CanCorrectRunLines = run.CanCorrectDetails;
        var growerResolver = await (canonicalGrowerService ?? new CanonicalGrowerService(dbContext)).LoadResolutionSetAsync(cancellationToken);
        run.DetailCorrections = await dbContext.ActualRunDetailCorrections.AsNoTracking()
            .Where(x => x.ActualRunId == id)
            .OrderBy(x => x.CorrectedAt).ThenBy(x => x.Id)
            .Select(x => new ActualRunDetailCorrectionViewModel(
                x.PreviousRunAt,
                x.NewRunAt,
                x.PreviousNotes != x.NewNotes,
                x.Reason,
                x.CorrectedByUser.DisplayName,
                x.CorrectedAt))
            .ToListAsync(cancellationToken);
        var revisions = await dbContext.ActualRunRevisions.AsNoTracking()
            .Where(x => x.ActualRunId == id)
            .Include(x => x.CreatedByUser)
            .Include(x => x.Entries)
                .ThenInclude(x => x.Room)
            .OrderBy(x => x.RevisionNumber)
            .ToListAsync(cancellationToken);
        run.RunRevisions = revisions.Select(revision => new ActualRunRevisionViewModel(
            revision.RevisionNumber,
            revision.IsCurrent,
            revision.OperationType,
            revision.Reason,
            revision.CreatedByUser?.DisplayName ?? "",
            revision.CreatedAt,
            revision.Entries
                .Where(x => x.TransactionType == ActualRunTransactionTypes.Depletion)
                .OrderBy(x => x.Id)
                .Select(x => new ActualRunRevisionLineViewModel(
                    x.Room.CropQcRoomName ?? x.Room.DisplayName ?? x.Room.Code,
                    growerResolver.DisplayName(x.GrowerName, x.GrowerNumberSnapshot ?? x.LotNumber),
                    x.GrowerNumberSnapshot ?? x.LotNumber,
                    x.LotNumber,
                    x.VarietyCode ?? "",
                    x.TreatmentSummarySnapshot ?? "No recorded treatment history",
                    x.BinsRun))
                .ToList()))
            .ToList();
        if (run.Facility == EmploymentFacilities.Wp)
        {
            run.SalesDeskOptions = await dbContext.SalesDesks.AsNoTracking()
                .Where(x => x.IsActive || x.Id == run.SalesDeskId)
                .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Name)
                .Select(x => new SalesDeskOptionViewModel(x.Id, x.Name, x.IsActive, x.Id == run.SalesDeskId))
                .ToListAsync(cancellationToken);
            run.SalesDeskCorrections = await dbContext.ActualRunSalesDeskCorrections.AsNoTracking()
                .Where(x => x.ActualRunId == id)
                .OrderBy(x => x.CorrectedAt).ThenBy(x => x.Id)
                .Select(x => new ActualRunSalesDeskCorrectionViewModel(
                    x.PreviousSalesDeskNameSnapshot ?? "Unassigned",
                    x.NewSalesDeskNameSnapshot,
                    x.Reason,
                    x.CorrectedByUser.DisplayName,
                    x.CorrectedAt))
                .ToListAsync(cancellationToken);
        }
        var contributionRows = await dbContext.BinsRunEntries.AsNoTracking()
            .Where(x => x.ActualRunId == id
                && x.ActualRunRevisionId != null
                && x.TransactionType == ActualRunTransactionTypes.Depletion
                && !x.IsReversed
                && x.ActualRunRevision!.IsCurrent)
            .OrderBy(x => x.RoomId)
            .ThenBy(x => x.LotNumber)
            .Select(x => new
            {
                x.Id,
                Facility = x.Warehouse.Code,
                Room = x.Room.CropQcRoomName ?? x.Room.DisplayName ?? x.Room.Code,
                Grower = x.GrowerName,
                GrowerNumber = x.GrowerNumberSnapshot ?? x.LotNumber,
                Lot = x.LotNumber,
                Variety = x.VarietyCode ?? "",
                ProductionType = x.ProductionTypeSnapshot ?? (x.FruitProfile == null ? (x.InventoryStatus ?? "") : x.FruitProfile.ProductionType),
                x.IsOrganicSnapshot,
                InventoryStatus = x.InventoryStatus ?? "",
                TreatmentSummary = x.TreatmentSummarySnapshot ?? "No recorded treatment history",
                x.TreatmentSignatureSnapshot,
                x.CropYear,
                Bins = x.BinsRun
            })
            .Take(250)
            .ToListAsync(cancellationToken);
        var treatmentApplicationIds = contributionRows
            .SelectMany(x => TreatmentApplicationIds(x.TreatmentSignatureSnapshot))
            .Distinct()
            .ToList();
        var treatmentReports = treatmentApplicationIds.Count == 0
            ? []
            : await dbContext.RoomTreatmentApplicationAttachments.AsNoTracking()
                .Where(x => treatmentApplicationIds.Contains(x.RoomTreatmentApplicationId) && !x.IsDeleted)
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
                .Select(x => new TreatmentReportLinkViewModel(x.RoomTreatmentApplicationId, x.Id, x.FileName, x.ContentType))
                .ToListAsync(cancellationToken);
        var reportsByApplication = treatmentReports.GroupBy(x => x.ApplicationId).ToDictionary(x => x.Key, x => x.ToList());
        run.TotalBins = contributionRows.Sum(x => x.Bins);
        run.Contributions = contributionRows.Select(x => new ActualRunContributionViewModel(
            x.Id,
            x.Facility,
            x.Room,
            growerResolver.DisplayName(x.Grower, x.GrowerNumber),
            x.GrowerNumber,
            x.Lot,
            x.Variety,
            x.ProductionType,
            x.IsOrganicSnapshot,
            x.InventoryStatus,
            x.TreatmentSummary,
            TreatmentApplicationIds(x.TreatmentSignatureSnapshot)
                .Where(reportsByApplication.ContainsKey)
                .SelectMany(applicationId => reportsByApplication[applicationId])
                .ToList(),
            x.CropYear,
            x.Bins,
            run.TotalBins <= 0 ? 0m : decimal.Round(x.Bins / (decimal)run.TotalBins * 100m, 4)))
            .ToList();

        try
        {
            var expectationRows = await dbContext.RunExpectations.AsNoTracking()
                .Where(x => x.ActualRunId == id)
                .OrderByDescending(x => x.RevisionNumber)
                .Take(50)
                .Select(x => new
                {
                    x.Id,
                    x.RevisionNumber,
                    x.TotalBins,
                    x.GrossPounds,
                    x.ExpectedPackoutPercent,
                    x.ExpectedPackedPounds,
                    x.ExpectedWholeBoxes,
                    x.ExpectedCullPounds,
                    x.ExpectedJuicePounds,
                    x.ExpectedPeelerPounds,
                    x.ExpectedWastePounds,
                    x.ConfidencePercent,
                    x.SizeDistributionSnapshotJson,
                    x.GradeDistributionSnapshotJson,
                    x.ConfigurationSnapshotJson,
                    x.CalculationVersion,
                    x.CalculatedAt,
                    x.RunAtSnapshot
                })
                .ToListAsync(cancellationToken);
            run.Expectations = expectationRows
                .Select(x =>
                {
                    RunExpectationMetadata.TryGetHistoricalReconstruction(x.ConfigurationSnapshotJson, out var reconstruction);
                    return new RunExpectationViewModel
                    {
                        Id = x.Id,
                        RevisionNumber = x.RevisionNumber,
                        TotalBins = x.TotalBins,
                        GrossPounds = x.GrossPounds,
                        ExpectedPackoutPercent = x.ExpectedPackoutPercent,
                        ExpectedPackedPounds = x.ExpectedPackedPounds,
                        ExpectedWholeBoxes = x.ExpectedWholeBoxes,
                        ExpectedCullPounds = x.ExpectedCullPounds,
                        ExpectedJuicePounds = x.ExpectedJuicePounds,
                        ExpectedPeelerPounds = x.ExpectedPeelerPounds,
                        ExpectedWastePounds = x.ExpectedWastePounds,
                        ConfidencePercent = x.ConfidencePercent,
                        SizeDistribution = DeserializeDistribution(x.SizeDistributionSnapshotJson),
                        GradeDistribution = DeserializeDistribution(x.GradeDistributionSnapshotJson),
                        CalculationVersion = x.CalculationVersion,
                        CalculatedAt = x.CalculatedAt,
                        RunAtSnapshot = x.RunAtSnapshot,
                        IsHistoricalReconstruction = reconstruction is not null,
                        ReconstructedAt = reconstruction?.ReconstructedAt,
                        PhysicalRunAt = reconstruction?.PhysicalRunAt,
                        QcEvidenceCutoff = reconstruction?.QcEvidenceCutoff,
                        ConfigurationBasis = reconstruction?.ConfigurationBasis,
                        CorrectionPackageIdentifier = reconstruction?.CorrectionPackageIdentifier
                    };
                })
                .ToList();
            run.CurrentExpectation = run.Expectations.SingleOrDefault(x => x.RevisionNumber == run.RevisionNumber);

            run.CanViewPackout = await userAccessService.HasAccessAsync(
                user,
                ApplicationAreas.PackoutResults,
                PageAccessLevel.View,
                cancellationToken);
            var packout = !run.CanViewPackout
                ? null
                : await dbContext.PackoutRuns.AsNoTracking()
                .Where(x => x.ActualRunId == id
                    || (x.ActualRunId == null
                        && x.BinsRunEntry != null
                        && x.BinsRunEntry.ActualRunId == id))
                .OrderByDescending(x => x.ActualRunId != null)
                .ThenByDescending(x => x.Id)
                .Select(x => new ActualRunPackoutViewModel
                {
                    Id = x.Id,
                    Status = x.Status,
                    DumpedBins = x.DumpedBins,
                    PackedPounds = x.PackedProductPounds,
                    JuicePounds = x.JuicePounds,
                    PeelerPounds = x.PeelerSlicerPounds,
                    WastePounds = x.WastePounds,
                    ActualPackoutPercent = x.ActualPackoutPercent,
                    AccuracyPercent = x.OverallAccuracyScore,
                    SizeAccuracyPercent = x.SizeAccuracyScore,
                    GradeAccuracyPercent = x.GradeAccuracyScore
                })
                .FirstOrDefaultAsync(cancellationToken);
            if (packout is not null)
            {
                packout.PackoutVariancePercent = packout.ActualPackoutPercent - run.CurrentExpectation?.ExpectedPackoutPercent;
                packout.Documents = await dbContext.PackoutReportSources.AsNoTracking()
                    .Where(x => x.PackoutRunId == packout.Id)
                    .OrderBy(x => x.Id)
                    .Select(x => new PackoutDocumentViewModel(
                        x.Id,
                        x.OriginalFileName,
                        x.FileSizeBytes,
                        x.UploadedAt,
                        x.UploadedByUser == null ? "Legacy upload" : x.UploadedByUser.DisplayName,
                        x.ParseStatus,
                        x.SafeDiagnostic,
                        x.StorageKey != null))
                    .ToListAsync(cancellationToken);
                var roomLotAllocations = await dbContext.PackoutSourceAllocations.AsNoTracking()
                    .Where(x => x.PackoutRunId == packout.Id)
                    .OrderBy(x => x.RunExpectationSource.RoomSnapshot)
                    .ThenBy(x => x.RunExpectationSource.LotSnapshot)
                    .Take(250)
                    .Select(x => new EstimatedAllocationViewModel(
                        x.RunExpectationSource.RoomSnapshot,
                        x.RunExpectationSource.GrowerSnapshot,
                        x.RunExpectationSource.LotSnapshot,
                        x.BinsContributed,
                        x.ContributionPercent,
                        x.AllocatedPackedPounds,
                        x.AllocatedWholeBoxes,
                        x.AllocatedResidualPounds,
                        x.AllocatedJuicePounds,
                        x.AllocatedPeelerPounds,
                        x.AllocatedWastePounds,
                        x.AllocationVersion))
                    .ToListAsync(cancellationToken);
                packout.Allocations = roomLotAllocations
                    .GroupBy(
                        x => new
                        {
                            Grower = x.Grower.Trim().ToUpperInvariant(),
                            Lot = x.Lot.Trim().ToUpperInvariant(),
                            x.AllocationVersion
                        })
                    .Select(x => new EstimatedAllocationViewModel(
                        string.Join(", ", x.Select(y => y.Room).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(y => y)),
                        x.First().Grower,
                        x.First().Lot,
                        x.Sum(y => y.Bins),
                        x.Sum(y => y.ContributionPercent),
                        x.Sum(y => y.PackedPounds),
                        x.Sum(y => y.WholeBoxes),
                        x.Sum(y => y.ResidualPounds),
                        x.Sum(y => y.JuicePounds),
                        x.Sum(y => y.PeelerPounds),
                        x.Sum(y => y.WastePounds),
                        x.Key.AllocationVersion))
                    .OrderBy(x => x.Lot, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            run.Packout = packout;
            run.CanUploadPackout = packout is null
                && run.Status == ActualRunStatuses.Active
                && await userAccessService.HasAccessAsync(user, ApplicationAreas.PackoutResults, PageAccessLevel.Create, cancellationToken);
            run.CanEditPackout = await userAccessService.HasAccessAsync(user, ApplicationAreas.PackoutResults, PageAccessLevel.Create, cancellationToken);
            run.CanAdminPackout = await userAccessService.HasAccessAsync(user, ApplicationAreas.PackoutResults, PageAccessLevel.Admin, cancellationToken);
        }
        catch (Exception exception) when (
            DatabaseFailureDiagnostics.Classify(exception).Category == DatabaseFailureCategory.SchemaMismatch)
        {
            var diagnostic = DatabaseFailureDiagnostics.Classify(exception);
            var referenceId = Guid.NewGuid().ToString("N")[..8];
            logger.LogError(
                exception,
                "Actual Run detail optional schema is unavailable. Reference={ReferenceId} ActualRunId={ActualRunId} ProviderCode={ProviderCode}. Base Actual Run and source contribution were loaded.",
                referenceId,
                id,
                diagnostic.ProviderCode ?? "None");
            run.DetailWarning =
                $"Run Expectation and Packout Result details are temporarily unavailable because the database update required by this release has not been completed. The Actual Run itself is unchanged. Reference {referenceId}.";
            run.OptionalDetailAvailable = false;
            run.CanViewPackout = false;
            run.CanUploadPackout = false;
            run.CanEditPackout = false;
            run.CanAdminPackout = false;
        }
        return run;
    }

    public async Task<BinsRunProjectionViewModel> GetProjectionAsync(BinsRunProjectionRequest request, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.BinsRun, PageAccessLevel.View, cancellationToken))
        {
            throw new UnauthorizedAccessException("Bins Run View access is required.");
        }

        if (request.RoomId is null)
        {
            throw new InvalidOperationException("Select a room before reviewing lot projections.");
        }

        var snapshots = await GetCurrentInventorySnapshotsAsync(request.WarehouseId, request.RoomId, cancellationToken);
        if (dbContext.CanonicalInventoryEnabled) snapshots = await CanonicalPlanningSnapshotsAsync(snapshots, cancellationToken);
        var currentSnapshots = snapshots.Where(x => x.CurrentBins > 0).ToList();
        var sampleData = await GetLatestSampleDataByLotAsync(currentSnapshots, cancellationToken);
        var selectedKeys = request.InventoryKeys
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var lots = currentSnapshots;
        var isSelection = selectedKeys.Count > 0;
        if (isSelection)
        {
            var byKey = currentSnapshots.ToDictionary(x => x.InventoryKey, StringComparer.OrdinalIgnoreCase);
            if (selectedKeys.Any(x => !byKey.ContainsKey(x)))
            {
                throw new InvalidOperationException("Selected inventory is not available in this room.");
            }

            lots = selectedKeys.Select(x => byKey[x]).ToList();
        }

        return BuildProjection(lots, sampleData, isSelection);
    }

    public async Task<IReadOnlyList<RunProjectionInventorySource>> SearchPlanningInventoryAsync(
        string? query,
        int? warehouseId,
        int? roomId,
        int take,
        CancellationToken cancellationToken)
    {
        var normalized = query?.Trim() ?? "";
        var current = await GetCurrentInventorySnapshotsAsync(warehouseId, roomId, cancellationToken);
        if (dbContext.CanonicalInventoryEnabled) current = await CanonicalPlanningSnapshotsAsync(current, cancellationToken);
        var snapshots = current
            .Where(x => x.CurrentBins > 0)
            .Where(x => normalized.Length == 0
                || x.Facility.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                || x.Room.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                || x.Grower.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                || x.Lot.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                || x.Variety.Contains(normalized, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Facility)
            .ThenBy(x => x.Room)
            .ThenBy(x => x.Grower)
            .ThenBy(x => x.Lot)
            .Take(Math.Clamp(take, 1, 100))
            .Select(ToPlanningInventory)
            .ToList();
        return snapshots;
    }

    public async Task<RunProjectionInventorySource?> GetPlanningInventoryAsync(string inventoryKey, CancellationToken cancellationToken)
    {
        var snapshot = await GetCurrentInventoryByKeyAsync(inventoryKey, cancellationToken);
        if (snapshot != null && dbContext.CanonicalInventoryEnabled)
            snapshot = (await CanonicalPlanningSnapshotsAsync([snapshot], cancellationToken)).Single();
        return snapshot is null || snapshot.CurrentBins <= 0 ? null : ToPlanningInventory(snapshot);
    }

    public async Task<string?> CreateAsync(BinsRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.BinsRun, PageAccessLevel.Edit, cancellationToken))
        {
            return "Bins Run Edit access is required to record bins run.";
        }

        return await SaveNewBalanceAsync(null, form, user, "Create", cancellationToken);
    }

    public async Task<string?> UpdateAsync(long id, BinsRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.BinsRun, PageAccessLevel.Edit, cancellationToken))
        {
            return "Bins Run Edit access is required to edit bins run.";
        }

        if (id <= 0)
        {
            return "Bins Run entry is required.";
        }

        return await SaveNewBalanceAsync(id, form, user, "Update", cancellationToken);
    }

    public async Task<string?> ReverseAsync(ReverseBinsRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.BinsRun, PageAccessLevel.Admin, cancellationToken))
        {
            return "Bins Run Admin access is required to reverse bins run.";
        }

        if (string.IsNullOrWhiteSpace(form.Reason))
        {
            return "Reason is required to reverse bins run.";
        }
        if (dbContext.CanonicalInventoryEnabled) return await ReverseCanonicalRunAsync(form.Id, null, form.OperationKey, form.Reason, user,
            CropQc.Shared.Inventory.InventoryCommandKind.ReverseRunEntry, JsonSerializer.Serialize(form), cancellationToken);

        await using var transaction = await BeginTransactionIfSupportedAsync(cancellationToken);
        var entry = await dbContext.BinsRunEntries
            .Include(x => x.InventoryAdjustment)
            .SingleOrDefaultAsync(x => x.Id == form.Id, cancellationToken);
        if (entry is null)
        {
            return "Bins Run entry was not found.";
        }

        if (entry.IsReversed)
        {
            return "Bins Run entry is already reversed.";
        }
        if (entry.IsReconciled)
        {
            return "This Bins Run is locked by finalized packout reconciliation. Reopen the actual run before reversing it.";
        }
        var identityError = await InventoryIdentityWriteGuard.RejectSupersededAsync(
            dbContext, entry.CropYear, entry.GrowerLotId, entry.FruitProfileId,
            $"Bins Run #{entry.Id} reversal", cancellationToken);
        if (identityError is not null) return identityError;

        var snapshot = await GetCurrentInventoryByEntryAsync(entry, cancellationToken);
        if (snapshot is null)
        {
            return "Selected inventory is no longer available in this room.";
        }

        var userId = await CurrentUserIdAsync(user, cancellationToken);
        var previous = snapshot.CurrentBins;
        var restored = previous + entry.BinsRun;
        var adjustment = CreateReversalAdjustment(snapshot, entry, previous, restored, userId, DateTimeOffset.UtcNow, $"Reversal of Bins Run #{entry.Id}: {form.Reason.Trim()}");
        adjustment.InventoryInvariantVersion = InventoryDeductionInvariantService.CurrentVersion;
        adjustment.InventoryOperationKey = $"binsrun:{entry.Id}:reversal";
        dbContext.RoomInventoryAdjustments.Add(adjustment);
        await dbContext.SaveChangesAsync(cancellationToken);

        var reversal = CopyAsReversal(entry, adjustment, previous, restored, userId, form.Reason.Trim());
        dbContext.BinsRunEntries.Add(reversal);

        entry.IsReversed = true;
        entry.ReversedAt = DateTimeOffset.UtcNow;
        entry.ReversedByUserId = userId;
        entry.ReverseReason = form.Reason.Trim();
        entry.UpdatedAt = DateTimeOffset.UtcNow;
        await AddAuditAsync("Reverse", entry, userId, new { previousAvailableBins = previous }, new { restoredAvailableBins = restored, form.Reason }, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        if (roomTreatmentService is not null)
        {
            var lineage = await roomTreatmentService.ReverseMovementsAsync(
                $"binsrun:{entry.Id}:treatment-reversal",
                TreatmentLineageMovementTypes.BinsRunReversal,
                null,
                null,
                entry.Id,
                DateTimeOffset.UtcNow,
                userId,
                cancellationToken);
            if (!lineage.Success) return lineage.Error;
        }
        await InventoryInvariant.ValidateBeforeCommitAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return null;
    }

    private bool AcceptPreview(ActualRunForm form)
    {
        if (form.PreviewAt is not { } at) return true; // Older explicit-slice clients.
        if (form.RunAt != at && (form.RunAt.Ticks % TimeSpan.TicksPerMinute != 0
            || BusinessTime.FormatPacificInput(form.RunAt) != BusinessTime.FormatPacificInput(at))) return false;
        // datetime-local displays minutes. Keep the exact reviewed instant, including
        // sub-minute receipt/application boundaries and repeated Pacific hours.
        form.RunAt = at.ToUniversalTime();
        return true;
    }

    public async Task<string?> CreateActualRunAsync(ActualRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!AcceptPreview(form)) return "Packing time changed. Refresh the allocation before saving.";
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.ActualRuns, PageAccessLevel.Edit, cancellationToken))
        {
            return "Actual Run Create access is required to record an Actual Run.";
        }

        form.Id = null;
        form.ConcurrencyVersion = 0;
        form.RunProjectionId = null;
        return await SaveActualRunAsync(form, user, null, null, cancellationToken);
    }

    public async Task<string?> UpdateActualRunAsync(long id, ActualRunForm form, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (!AcceptPreview(form)) return "Packing time changed. Refresh the allocation before saving.";
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.ActualRuns, PageAccessLevel.Admin, cancellationToken))
        {
            return "Actual Run Admin access is required to correct an Actual Run.";
        }

        form.Id = id;
        form.RunProjectionId = null;
        if (dbContext.CanonicalInventoryEnabled && (await dbContext.InventoryCommands.AsNoTracking().AnyAsync(x => x.OperationKey == form.OperationKey, cancellationToken)
            || !await dbContext.ActualRuns.AnyAsync(r => r.Id == id && r.RunAt == form.RunAt, cancellationToken)
            || await HasActualRunLineChangesAsync(id, form.Lines, cancellationToken)))
            return await SaveCanonicalActualRunAsync(form, user, cancellationToken);
        if (!string.IsNullOrWhiteSpace(form.OperationKey)
            && await dbContext.ActualRunRevisions.AsNoTracking()
                .AnyAsync(x => x.OperationKey == form.OperationKey.Trim() && x.ActualRunId == id, cancellationToken))
        {
            return null;
        }
        if (!await HasActualRunLineChangesAsync(id, form.Lines, cancellationToken))
        {
            var result = await CorrectActualRunDetailsAsync(new CorrectActualRunDetailsForm
            {
                Id = id,
                ConcurrencyVersion = form.ConcurrencyVersion,
                OperationKey = form.OperationKey,
                RunAt = form.RunAt,
                Notes = form.Notes,
                Reason = form.CorrectionReason ?? ""
            }, user, cancellationToken);
            return result.Error;
        }
        return await SaveActualRunAsync(form, user, null, null, cancellationToken);
    }

    public async Task<string?> CorrectActualRunSalesDeskAsync(
        CorrectActualRunSalesDeskForm form,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.ActualRuns, PageAccessLevel.Admin, cancellationToken))
            return "Actual Run Admin access is required to assign or correct a Sales Desk.";
        if (string.IsNullOrWhiteSpace(form.OperationKey) || form.OperationKey.Trim().Length > 64)
            return "The correction request identifier is invalid. Refresh and retry.";
        if (string.IsNullOrWhiteSpace(form.Reason)) return "A Sales Desk correction reason is required.";
        if (form.Reason.Trim().Length > 1000) return "The Sales Desk correction reason is too long.";
        if (form.SalesDeskId is null) return "Select the new Sales Desk.";

        var userId = await CurrentUserIdAsync(user, cancellationToken);
        if (userId is null) return "The current user account could not be resolved.";
        await using var transaction = await BeginTransactionIfSupportedAsync(cancellationToken);
        var operationKey = form.OperationKey.Trim();
        var existingCorrection = await dbContext.ActualRunSalesDeskCorrections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OperationKey == operationKey, cancellationToken);
        if (existingCorrection is not null)
        {
            if (existingCorrection.ActualRunId != form.Id
                || existingCorrection.ExpectedConcurrencyVersion != form.ConcurrencyVersion
                || existingCorrection.NewSalesDeskId != form.SalesDeskId
                || !string.Equals(existingCorrection.Reason, form.Reason.Trim(), StringComparison.Ordinal))
                return "The correction request identifier was already used for a different Sales Desk correction. Refresh and retry.";
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var run = await dbContext.ActualRuns.SingleOrDefaultAsync(x => x.Id == form.Id, cancellationToken);
        if (run is null) return "Actual Run was not found.";
        if (run.ConcurrencyVersion != form.ConcurrencyVersion)
            return "Conflict detected: this Actual Run changed. Reload before correcting its Sales Desk.";
        var facility = run.RunFacilityCodeSnapshot ?? await dbContext.Warehouses.AsNoTracking()
            .Where(x => x.Id == run.RunFacilityWarehouseId).Select(x => x.Code).SingleOrDefaultAsync(cancellationToken);
        if (facility != EmploymentFacilities.Wp)
            return "Sales Desk attribution applies only to WP Actual Runs.";
        var newDesk = await dbContext.SalesDesks.SingleOrDefaultAsync(x => x.Id == form.SalesDeskId && x.IsActive, cancellationToken);
        if (newDesk is null) return "Select an active Sales Desk.";
        if (run.SalesDeskId == newDesk.Id)
            return "The selected Sales Desk is already assigned; no correction was written.";

        var now = DateTimeOffset.UtcNow;
        var previousConcurrencyVersion = run.ConcurrencyVersion;
        var correction = new ActualRunSalesDeskCorrection
        {
            ActualRunId = run.Id,
            OperationKey = operationKey,
            ExpectedConcurrencyVersion = form.ConcurrencyVersion,
            PreviousSalesDeskId = run.SalesDeskId,
            PreviousSalesDeskNameSnapshot = run.SalesDeskNameSnapshot,
            NewSalesDeskId = newDesk.Id,
            NewSalesDeskNameSnapshot = newDesk.Name,
            Reason = form.Reason.Trim(),
            CorrectedByUserId = userId.Value,
            CorrectedAt = now
        };
        dbContext.ActualRunSalesDeskCorrections.Add(correction);
        run.SalesDeskId = newDesk.Id;
        run.SalesDeskNameSnapshot = newDesk.Name;
        run.ConcurrencyVersion++;
        run.UpdatedByUserId = userId;
        run.UpdatedAt = now;
        dbContext.AuditLogs.Add(new AuditLog
        {
            Action = correction.PreviousSalesDeskId is null ? "ActualRunSalesDeskAssigned" : "ActualRunSalesDeskCorrected",
            EntityName = nameof(ActualRun),
            EntityKey = run.Id.ToString(),
            UserId = userId,
            BeforeValuesJson = JsonSerializer.Serialize(new { correction.PreviousSalesDeskId, SalesDesk = correction.PreviousSalesDeskNameSnapshot ?? "Unassigned", ConcurrencyVersion = previousConcurrencyVersion }),
            AfterValuesJson = JsonSerializer.Serialize(new { correction.NewSalesDeskId, SalesDesk = correction.NewSalesDeskNameSnapshot, correction.Reason, InventoryDelta = 0, TreatmentDelta = 0, RunQuantityDelta = 0 }),
            SourceApplication = SourceApplication,
            CreatedAt = now
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return null;
    }

    public async Task<ActualRunDetailCorrectionResult> CorrectActualRunDetailsAsync(
        CorrectActualRunDetailsForm form,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.ActualRuns, PageAccessLevel.Admin, cancellationToken))
            return new("Actual Run Admin access is required to correct run details.");
        if (string.IsNullOrWhiteSpace(form.OperationKey) || form.OperationKey.Trim().Length > 64)
            return new("The correction request identifier is invalid. Refresh and retry.");
        if (string.IsNullOrWhiteSpace(form.Reason))
            return new("A run detail correction reason is required.");
        var reason = form.Reason.Trim();
        if (reason.Length > 1000) return new("The run detail correction reason is too long.");
        var notes = string.IsNullOrWhiteSpace(form.Notes) ? null : form.Notes.Trim();
        if (notes?.Length > 1000) return new("Run notes cannot exceed 1000 characters.");

        var newRunAt = form.RunAt.ToUniversalTime();
        if (dbContext.Database.IsNpgsql())
            newRunAt = new(newRunAt.Ticks - newRunAt.Ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
        if (newRunAt > BusinessTime.UtcNow.AddMinutes(5))
            return new("Run date/time cannot be more than five minutes in the future.");
        var userId = await CurrentUserIdAsync(user, cancellationToken);
        if (userId is null) return new("The current user account could not be resolved.");

        await using var transaction = await BeginTransactionIfSupportedAsync(cancellationToken);
        var operationKey = form.OperationKey.Trim();
        var existing = await dbContext.ActualRunDetailCorrections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OperationKey == operationKey, cancellationToken);
        if (existing is not null)
        {
            if (existing.ActualRunId != form.Id
                || existing.ExpectedConcurrencyVersion != form.ConcurrencyVersion
                || existing.NewRunAt != newRunAt
                || !string.Equals(existing.NewNotes, notes, StringComparison.Ordinal)
                || !string.Equals(existing.Reason, reason, StringComparison.Ordinal))
                return new("The correction request identifier was already used for a different run detail correction. Refresh and retry.");
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return new(null, true);
        }

        var run = await dbContext.ActualRuns.SingleOrDefaultAsync(x => x.Id == form.Id, cancellationToken);
        if (run is null) return new("Actual Run was not found.");
        if (run.Status != ActualRunStatuses.Active) return new("Only an active Actual Run can have its details corrected.");
        if (run.ConcurrencyVersion != form.ConcurrencyVersion)
            return new("Conflict detected: this Actual Run changed. Reload before correcting its details.");
        if (dbContext.CanonicalInventoryEnabled && run.RunAt != newRunAt)
            return new("Use Correct Run Lines to revalidate inventory at the new packing time.");
        if (run.RunAt == newRunAt && string.Equals(run.Notes, notes, StringComparison.Ordinal))
            return new("No run details changed.");

        var now = BusinessTime.UtcNow;
        var previousRunAt = run.RunAt;
        var previousNotes = run.Notes;
        var previousConcurrencyVersion = run.ConcurrencyVersion;
        dbContext.ActualRunDetailCorrections.Add(new ActualRunDetailCorrection
        {
            ActualRunId = run.Id,
            OperationKey = operationKey,
            ExpectedConcurrencyVersion = form.ConcurrencyVersion,
            PreviousRunAt = previousRunAt,
            NewRunAt = newRunAt,
            PreviousNotes = previousNotes,
            NewNotes = notes,
            Reason = reason,
            CorrectedByUserId = userId.Value,
            CorrectedAt = now
        });
        run.RunAt = newRunAt;
        run.Notes = notes;
        run.UpdatedAt = now;
        run.UpdatedByUserId = userId;
        run.ConcurrencyVersion++;
        dbContext.AuditLogs.Add(new AuditLog
        {
            Action = "ActualRunDetailsCorrected",
            EntityName = nameof(ActualRun),
            EntityKey = run.Id.ToString(),
            UserId = userId,
            BeforeValuesJson = JsonSerializer.Serialize(new { RunAt = previousRunAt, Notes = previousNotes, ConcurrencyVersion = previousConcurrencyVersion }),
            AfterValuesJson = JsonSerializer.Serialize(new
            {
                RunAt = newRunAt,
                Notes = notes,
                Reason = reason,
                ConcurrencyVersion = run.ConcurrencyVersion,
                InventoryDelta = 0,
                TreatmentDelta = 0,
                RunQuantityDelta = 0,
                RevisionDelta = 0,
                ExpectationDelta = 0,
                PackoutDelta = 0
            }),
            SourceApplication = SourceApplication,
            CreatedAt = now
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return new(null);
    }

    public async Task<string?> ApproveActualRunOverrideAsync(
        ApproveActualRunOverrideForm form,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.ActualRuns, PageAccessLevel.Admin, cancellationToken))
        {
            return "Actual Run Admin access is required to approve an inventory shortage.";
        }

        if (string.IsNullOrWhiteSpace(form.Reason))
        {
            return "An administrator override reason is required.";
        }

        var approverId = await CurrentUserIdAsync(user, cancellationToken);
        if (approverId is null)
        {
            return "The approving user account could not be resolved.";
        }

        var request = await dbContext.ActualRunOverrideRequests
            .Include(x => x.Lines)
            .SingleOrDefaultAsync(x => x.Id == form.RequestId, cancellationToken);
        if (request is null || request.Status != ActualRunOverrideStatuses.Pending)
        {
            return "The override request was not found or is no longer pending.";
        }

        if (request.RequestedByUserId == approverId.Value)
        {
            return "The user who requested an overdraw cannot approve their own override.";
        }

        var actualRunForm = new ActualRunForm
        {
            Id = request.ActualRunId,
            ConcurrencyVersion = request.ExpectedConcurrencyVersion ?? 0,
            OperationKey = request.OperationKey,
            RunProjectionId = null,
            RunAt = request.RunAt,
            Notes = request.Notes,
            CorrectionReason = form.Reason.Trim(),
            RunFacilityWarehouseId = request.RunFacilityWarehouseId,
            SalesDeskId = request.SalesDeskId,
            Lines = request.Lines.Select(x => new ActualRunLineForm
            {
                InventoryKey = LedgerInventoryKey(x.WarehouseId, x.RoomId, x.CropYear, x.LotNumber, x.VarietyCode, x.FruitProfileId, x.GrowerLotId),
                TreatmentSignature = x.TreatmentSignature ?? "",
                BinsRun = x.RequestedBins,
                ExpectedAvailableBins = x.AvailableBins,
                RunProjectionSourceId = x.RunProjectionSourceId
            }).ToList()
        };

        return await SaveActualRunAsync(actualRunForm, user, request, form.Reason.Trim(), cancellationToken);
    }

    public async Task<string?> CancelActualRunAsync(
        CancelActualRunForm form,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (!await userAccessService.HasAccessAsync(user, ApplicationAreas.ActualRuns, PageAccessLevel.Admin, cancellationToken))
        {
            return "Actual Run Admin access is required to cancel an Actual Run.";
        }

        if (string.IsNullOrWhiteSpace(form.Reason))
        {
            return "A cancellation reason is required.";
        }

        if (string.IsNullOrWhiteSpace(form.OperationKey))
        {
            return "The cancellation request identifier is required.";
        }
        if (dbContext.CanonicalInventoryEnabled) return await ReverseCanonicalRunAsync(form.Id, form.ConcurrencyVersion, form.OperationKey, form.Reason, user,
            CropQc.Shared.Inventory.InventoryCommandKind.CancelRun, JsonSerializer.Serialize(form), cancellationToken, form);

        await using var transaction = await BeginTransactionIfSupportedAsync(cancellationToken);
        if (await dbContext.ActualRunRevisions.AsNoTracking().AnyAsync(x => x.OperationKey == form.OperationKey, cancellationToken))
        {
            return null;
        }

        var run = await dbContext.ActualRuns
            .Include(x => x.Revisions)
            .Include(x => x.Entries)
            .SingleOrDefaultAsync(x => x.Id == form.Id, cancellationToken);
        if (run is null)
        {
            return "Actual Run was not found.";
        }

        if (run.Status == ActualRunStatuses.Canceled)
        {
            return "Actual Run is already canceled.";
        }

        if (run.ConcurrencyVersion != form.ConcurrencyVersion)
        {
            var conflictUserId = await CurrentUserIdAsync(user, cancellationToken);
            dbContext.AuditLogs.Add(new AuditLog
            {
                Action = "ConcurrencyConflict",
                EntityName = nameof(ActualRun),
                EntityKey = run.Id.ToString(),
                UserId = conflictUserId,
                BeforeValuesJson = JsonSerializer.Serialize(new { ExpectedVersion = form.ConcurrencyVersion }),
                AfterValuesJson = JsonSerializer.Serialize(new { CurrentVersion = run.ConcurrencyVersion, Operation = "Cancel" }),
                SourceApplication = SourceApplication,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await dbContext.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            return "The Actual Run changed after this page loaded. Reload before canceling.";
        }

        if (run.Entries.Any(x => !x.IsReversed && x.IsReconciled))
        {
            return "This Actual Run is locked by finalized packout reconciliation. Reopen the reconciliation before canceling it.";
        }

        var userId = await CurrentUserIdAsync(user, cancellationToken);
        if (userId is null)
        {
            return "The current user account could not be resolved.";
        }

        var revision = new ActualRunRevision
        {
            ActualRun = run,
            RevisionNumber = run.CurrentRevisionNumber + 1,
            OperationType = ActualRunRevisionTypes.Cancel,
            OperationKey = form.OperationKey.Trim(),
            IsCurrent = true,
            Reason = form.Reason.Trim(),
            CreatedByUserId = userId,
            CreatedAt = DateTimeOffset.UtcNow
        };
        foreach (var oldRevision in run.Revisions.Where(x => x.IsCurrent))
        {
            oldRevision.IsCurrent = false;
        }
        dbContext.ActualRunRevisions.Add(revision);
        await dbContext.SaveChangesAsync(cancellationToken);

        var activeEntries = run.Entries
            .Where(x => x.TransactionType == ActualRunTransactionTypes.Depletion && !x.IsReversed)
            .OrderBy(x => x.Id)
            .ToList();
        await ReverseEntriesAsync(run, revision, activeEntries, userId.Value, form.Reason.Trim(), cancellationToken);

        run.Status = ActualRunStatuses.Canceled;
        run.CancellationReason = form.Reason.Trim();
        run.CanceledByUserId = userId;
        run.CanceledAt = DateTimeOffset.UtcNow;
        run.UpdatedByUserId = userId;
        run.UpdatedAt = DateTimeOffset.UtcNow;
        run.CurrentRevisionNumber = revision.RevisionNumber;
        run.ConcurrencyVersion++;
        await AddActualRunAuditAsync("Cancel", run, revision, userId.Value, new
        {
            form.Reason,
            ReversedEntryIds = activeEntries.Select(x => x.Id),
            RestoredBins = activeEntries.Sum(x => x.BinsRun)
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return null;
    }

    private async Task<string?> SaveActualRunAsync(
        ActualRunForm form,
        ClaimsPrincipal user,
        ActualRunOverrideRequest? approvedOverride,
        string? approvalReason,
        CancellationToken cancellationToken)
    {
        if (dbContext.CanonicalInventoryEnabled)
            return await SaveCanonicalActualRunAsync(form, user, cancellationToken);
        if (string.IsNullOrWhiteSpace(form.OperationKey))
        {
            return "The save request identifier is required.";
        }
        var correctionReason = NormalizeOptional(form.CorrectionReason);
        if (form.Id is not null && string.IsNullOrWhiteSpace(correctionReason))
        {
            return "A correction reason is required when changing Actual Run lines.";
        }
        if (correctionReason?.Length > 1000)
        {
            return "The Actual Run correction reason is too long.";
        }
        if (form.Id is not null && form.RunAt.ToUniversalTime() > BusinessTime.UtcNow.AddMinutes(5))
        {
            return "Run date/time cannot be more than five minutes in the future.";
        }

        var normalizedLines = form.Lines
            .Where(x => !string.IsNullOrWhiteSpace(x.InventoryKey) || x.BinsRun != 0)
            .ToList();
        if (normalizedLines.Count == 0)
        {
            return "Select at least one room-lot row.";
        }

        if (normalizedLines.Any(x => x.BinsRun <= 0))
        {
            return "Bins being pulled must be greater than zero for every selected room-lot row.";
        }

        if (normalizedLines.Select(x => $"{x.InventoryKey.Trim()}|{x.TreatmentSignature.Trim()}|{x.TreatmentSegmentId}").Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalizedLines.Count)
        {
            return "Each room-lot combination may appear only once in an Actual Run.";
        }

        var userId = await CurrentUserIdAsync(user, cancellationToken);
        if (userId is null)
        {
            return "The current user account could not be resolved.";
        }

        var canAdminEitherFacility = await userAccessService.HasAccessAsync(
                user,
                ApplicationAreas.ActualRuns,
                PageAccessLevel.Admin,
                cancellationToken)
            || await userAccessService.HasAccessAsync(
                user,
                ApplicationAreas.BinsRun,
                PageAccessLevel.Admin,
                cancellationToken);

        await using var transaction = await BeginTransactionIfSupportedAsync(cancellationToken);
        var duplicateRevision = await dbContext.ActualRunRevisions.AsNoTracking()
            .Where(x => x.OperationKey == form.OperationKey.Trim())
            .Select(x => (long?)x.ActualRunId)
            .SingleOrDefaultAsync(cancellationToken);
        if (duplicateRevision is not null)
        {
            return form.Id is null || duplicateRevision == form.Id
                ? null
                : "The save request identifier was already used for a different Actual Run.";
        }

        ActualRun? run = null;
        List<BinsRunEntry> activeEntries = [];
        if (form.Id is long id)
        {
            run = await dbContext.ActualRuns
                .Include(x => x.Revisions)
                .Include(x => x.Entries)
                .SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (run is null)
            {
                return "Actual Run was not found.";
            }

            if (run.Status == ActualRunStatuses.Canceled)
            {
                return "A canceled Actual Run cannot be edited.";
            }

            if (run.ConcurrencyVersion != form.ConcurrencyVersion)
            {
                return "Conflict detected: another user changed this Actual Run. Reload and review the current room balances.";
            }

            activeEntries = run.Entries
                .Where(x => x.TransactionType == ActualRunTransactionTypes.Depletion && !x.IsReversed)
                .OrderBy(x => x.Id)
                .ToList();
            if (activeEntries.Any(x => x.IsReconciled))
            {
                return "This Actual Run is locked by finalized packout reconciliation. Reopen the reconciliation before editing it.";
            }
        }

        var parsed = new List<(ActualRunLineForm Form, int WarehouseId, int RoomId, int? CropYear, string Lot, string Variety, int? FruitProfileId, int? GrowerLotId)>();
        foreach (var line in normalizedLines)
        {
            if (!TryParseLedgerInventoryKey(line.InventoryKey, out var warehouseId, out var roomId, out var cropYear, out var lot, out var variety, out var fruitProfileId, out var growerLotId, requireVariety: false))
            {
                return "One or more selected inventory rows are not room-ledger inventory.";
            }
            parsed.Add((line, warehouseId, roomId, cropYear, lot, variety, fruitProfileId, growerLotId));
        }

        var warehouseIds = parsed.Select(x => x.WarehouseId).Distinct().ToList();
        if (warehouseIds.Count != 1)
        {
            return "All room-lot rows in one Actual Run must belong to the same facility.";
        }

        var roomIds = parsed.Select(x => x.RoomId).Distinct().ToList();
        var sealError = await RoomMovementSealGuard.ValidateAsync(dbContext, roomIds, [], BusinessTime, cancellationToken);
        if (sealError is not null) return sealError;
        var snapshots = await GetCurrentInventorySnapshotsForRoomsAsync(warehouseIds[0], roomIds, null, cancellationToken);
        var growerResolver = await (canonicalGrowerService ?? new CanonicalGrowerService(dbContext)).LoadResolutionSetAsync(cancellationToken);
        snapshots = snapshots.Select(x => ResolveActualRunGrowerNumber(x, growerResolver)).ToList();
        var treatmentSelections = await BuildActualRunCorrectionTreatmentPlanAsync(snapshots, activeEntries, cancellationToken);
        var resolved = new List<(ActualRunLineForm Form, InventorySnapshot Snapshot, TreatmentSegmentSelection Treatment, int EffectiveAvailable)>();
        foreach (var line in parsed)
        {
            var candidates = snapshots.Where(x =>
                    x.RoomId == line.RoomId
                    && x.CropYear == line.CropYear
                    && string.Equals(x.Lot, line.Lot, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.Variety, line.Variety, StringComparison.OrdinalIgnoreCase)
                    && (line.FruitProfileId is null || x.FruitProfileId == line.FruitProfileId)
                    && (line.GrowerLotId is null || x.GrowerLotId == line.GrowerLotId))
                .ToList();
            if (candidates.Count != 1)
            {
                return $"Room inventory is no longer available for lot {line.Lot} / {line.Variety}.";
            }
            var snapshot = candidates[0];
            var ledgerSnapshot = ToLedgerSnapshot(snapshot);
            if (!treatmentSelections.TryGetValue(RoomTreatmentService.SelectionLookupKey(ledgerSnapshot), out var selections))
            {
                return $"{ActualRunLineLabel(snapshot)} has treatment lineage that could not be resolved for correction.";
            }
            var selectedTreatment = ResolveTreatmentSelection(
                selections,
                line.Form.TreatmentSegmentId,
                line.Form.TreatmentSignature,
                x => x.SegmentId,
                x => x.TreatmentSignature);
            if (selectedTreatment is null)
            {
                return $"{ActualRunLineLabel(snapshot)} has multiple treatment histories. Select the exact treatment segment being packed.";
            }
            if (!selectedTreatment.IsAvailable)
            {
                return selectedTreatment.UnavailableReason
                    ?? $"{ActualRunLineLabel(snapshot)} has treatment lineage that requires review and cannot be packed.";
            }
            resolved.Add((line.Form, snapshot, selectedTreatment, selectedTreatment.CurrentBins));
        }

        foreach (var item in resolved)
        {
            if (item.Snapshot.CropYear is null)
            {
                return $"{ActualRunLineLabel(item.Snapshot)} is missing crop year and cannot be added to an Actual Run.";
            }
            if (item.Snapshot.CropYear < AuthoritativeStartCropYear)
            {
                continue;
            }

            var missing = new List<string>();
            if (item.Snapshot.FruitProfileId is null || string.IsNullOrWhiteSpace(item.Snapshot.Variety)) missing.Add("canonical variety/profile");
            if (string.IsNullOrWhiteSpace(item.Snapshot.ProductionType)) missing.Add("production type");
            if (item.Snapshot.IsOrganic is null) missing.Add("Organic/Conventional status");
            if (string.IsNullOrWhiteSpace(item.Snapshot.GrowerNumber)) missing.Add("authoritative Grower Number");
            if (missing.Count > 0)
            {
                return $"{ActualRunLineLabel(item.Snapshot)} cannot be added because it is missing {string.Join(", ", missing)}.";
            }
        }
        var isAuthoritative = resolved.Any(x => x.Snapshot.CropYear >= AuthoritativeStartCropYear);

        var facilityResolution = approvedOverride is null
            ? await ResolveRunFacilityAsync(
                userId.Value,
                form.RunFacilityWarehouseId,
                run,
                canAdminEitherFacility,
                form.RunAt,
                isAuthoritative,
                cancellationToken)
            : isAuthoritative
                ? await ResolveApprovedOverrideFacilityAsync(approvedOverride, run, cancellationToken)
                : RunFacilityResolution.NotAuthoritative();
        if (facilityResolution.Error is not null)
        {
            return facilityResolution.Error;
        }

        SalesDesk? resolvedSalesDesk = null;
        if (facilityResolution.Code == EmploymentFacilities.Wp)
        {
            if (run is not null)
            {
                if (form.SalesDeskId != run.SalesDeskId)
                    return "A normal Actual Run correction must retain its Sales Desk. Use the audited Sales Desk correction workflow.";
                if (run.SalesDeskId is int existingDeskId)
                {
                    resolvedSalesDesk = await dbContext.SalesDesks.SingleOrDefaultAsync(x => x.Id == existingDeskId, cancellationToken);
                    if (resolvedSalesDesk is null) return "The Actual Run's Sales Desk no longer exists and requires review.";
                }
            }
            else
            {
                if (form.SalesDeskId is null) return "Select a Sales Desk for this WP Actual Run.";
                resolvedSalesDesk = await dbContext.SalesDesks.SingleOrDefaultAsync(x => x.Id == form.SalesDeskId && x.IsActive, cancellationToken);
                if (resolvedSalesDesk is null) return "Select an active Sales Desk for this WP Actual Run.";
            }
        }
        else if (facilityResolution.Code == EmploymentFacilities.Ebs && form.SalesDeskId is not null)
        {
            return "Sales Desk attribution is not valid for EBS Actual Runs.";
        }

        var shortages = resolved
            .Where(x => x.Form.BinsRun > x.EffectiveAvailable)
            .Select(x => new
            {
                x.Form,
                x.Snapshot,
                Available = x.EffectiveAvailable,
                Shortage = x.Form.BinsRun - x.EffectiveAvailable
            })
            .ToList();
        if (shortages.Count > 0 && approvedOverride is null)
        {
            var existingRequest = await dbContext.ActualRunOverrideRequests.AsNoTracking()
                .Where(x => x.OperationKey == form.OperationKey.Trim())
                .Select(x => (long?)x.Id)
                .SingleOrDefaultAsync(cancellationToken);
            if (existingRequest is not null)
            {
                return $"Inventory shortage override request #{existingRequest.Value} is pending administrator approval.";
            }

            var request = new ActualRunOverrideRequest
            {
                ActualRunId = run?.Id,
                RunProjectionId = null,
                OperationType = run is null ? ActualRunRevisionTypes.Create : ActualRunRevisionTypes.Edit,
                OperationKey = form.OperationKey.Trim(),
                Status = ActualRunOverrideStatuses.Pending,
                ExpectedConcurrencyVersion = run?.ConcurrencyVersion,
                RunAt = form.RunAt,
                Notes = NormalizeOptional(form.Notes),
                RequestedByUserId = userId.Value,
                RequestedAt = DateTimeOffset.UtcNow,
                RunFacilityWarehouseId = facilityResolution.WarehouseId,
                RunFacilityCodeSnapshot = facilityResolution.Code,
                RunFacilityAssignmentSource = facilityResolution.AssignmentSource,
                SalesDeskId = resolvedSalesDesk?.Id,
                SalesDeskNameSnapshot = resolvedSalesDesk?.Name
            };
            foreach (var item in resolved)
            {
                request.Lines.Add(new ActualRunOverrideRequestLine
                {
                    WarehouseId = item.Snapshot.WarehouseId,
                    RoomId = item.Snapshot.RoomId,
                    CropYear = item.Snapshot.CropYear,
                    GrowerLotId = item.Snapshot.GrowerLotId,
                    FruitProfileId = item.Snapshot.FruitProfileId,
                    GrowerName = item.Snapshot.Grower,
                    LotNumber = item.Snapshot.Lot,
                    PoolStart = item.Snapshot.PoolStart,
                    VarietyCode = item.Snapshot.Variety,
                    InventoryStatus = item.Snapshot.InventoryStatus,
                    AvailableBins = item.EffectiveAvailable,
                    RequestedBins = item.Form.BinsRun,
                    ShortageBins = Math.Max(0, item.Form.BinsRun - item.EffectiveAvailable),
                    RunProjectionSourceId = item.Form.RunProjectionSourceId,
                    TreatmentSignature = item.Form.TreatmentSignature
                });
            }
            dbContext.ActualRunOverrideRequests.Add(request);
            dbContext.AuditLogs.Add(new AuditLog
            {
                Action = "OverdrawAttempt",
                EntityName = nameof(ActualRunOverrideRequest),
                EntityKey = form.OperationKey.Trim(),
                UserId = userId,
                AfterValuesJson = JsonSerializer.Serialize(new
                {
                    ActualRunId = run?.Id,
                    CorrectionReason = correctionReason,
                    Rows = shortages.Select(x => new
                    {
                        x.Snapshot.RoomId,
                        x.Snapshot.Lot,
                        x.Snapshot.Variety,
                        x.Available,
                        Requested = x.Form.BinsRun,
                        x.Shortage
                    })
                }),
                SourceApplication = SourceApplication,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await dbContext.SaveChangesAsync(cancellationToken);
            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            return $"Inventory shortage override request #{request.Id} is pending approval by a different administrator.";
        }

        if (approvedOverride is not null)
        {
            if (approvedOverride.Status != ActualRunOverrideStatuses.Pending)
            {
                return "The override request is no longer pending.";
            }
            if (approvedOverride.RequestedByUserId == userId.Value)
            {
                return "The user who requested an overdraw cannot approve their own override.";
            }
            if (shortages.Count > 0)
                return "A shortage approval cannot create physical inventory. Correct receiving or custody evidence before consuming additional bins.";
            if (string.IsNullOrWhiteSpace(approvalReason))
            {
                return "An administrator override reason is required.";
            }
        }

        var now = DateTimeOffset.UtcNow;
        if (run is null)
        {
            run = new ActualRun
            {
                RunProjectionId = null,
                Status = ActualRunStatuses.Active,
                CurrentRevisionNumber = 0,
                ConcurrencyVersion = 1,
                RunAt = form.RunAt,
                Notes = NormalizeOptional(form.Notes),
                CreatedByUserId = userId,
                CreatedAt = now,
                RunFacilityWarehouseId = facilityResolution.WarehouseId,
                RunFacilityCodeSnapshot = facilityResolution.Code,
                RunFacilityAssignmentSource = facilityResolution.AssignmentSource,
                RunFacilityAssignedByUserId = userId,
                RunFacilityAssignedAt = now,
                SalesDeskId = resolvedSalesDesk?.Id,
                SalesDeskNameSnapshot = resolvedSalesDesk?.Name
            };
            dbContext.ActualRuns.Add(run);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        var operationType = activeEntries.Count == 0
            ? ActualRunRevisionTypes.Create
            : ActualRunRevisionTypes.Edit;
        var revision = new ActualRunRevision
        {
            ActualRunId = run.Id,
            RevisionNumber = run.CurrentRevisionNumber + 1,
            OperationType = operationType,
            OperationKey = form.OperationKey.Trim(),
            IsCurrent = true,
            Reason = operationType == ActualRunRevisionTypes.Edit ? approvalReason ?? correctionReason : null,
            CreatedByUserId = userId,
            CreatedAt = now
        };
        foreach (var oldRevision in run.Revisions.Where(x => x.IsCurrent))
        {
            oldRevision.IsCurrent = false;
        }
        dbContext.ActualRunRevisions.Add(revision);
        await dbContext.SaveChangesAsync(cancellationToken);

        if (activeEntries.Count > 0)
        {
            await ReverseEntriesAsync(run, revision, activeEntries, userId.Value, revision.Reason ?? "Actual Run revision", cancellationToken);
        }

        var createdEntries = new List<BinsRunEntry>(resolved.Count);
        var canonicalBalances = resolved
            .Select(x => x.Snapshot)
            .DistinctBy(x => x.InventoryKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                x => x.InventoryKey,
                x => x.CurrentBins + activeEntries.Where(entry => SameInventory(entry, x)).Sum(entry => entry.BinsRun),
                StringComparer.OrdinalIgnoreCase);
        foreach (var item in resolved)
        {
            var previous = item.EffectiveAvailable;
            var next = previous - item.Form.BinsRun;
            var canonicalPrevious = canonicalBalances[item.Snapshot.InventoryKey];
            var canonicalNext = canonicalPrevious - item.Form.BinsRun;
            canonicalBalances[item.Snapshot.InventoryKey] = canonicalNext;
            var isOverride = item.Form.BinsRun > previous;
            var adjustment = CreateAdjustment(
                item.Snapshot,
                -item.Form.BinsRun,
                canonicalPrevious,
                canonicalNext,
                AdjustmentType,
                userId,
                form.RunAt,
                form.Notes);
            adjustment.InventoryInvariantVersion = InventoryDeductionInvariantService.CurrentVersion;
            adjustment.InventoryOperationKey = $"actualrun:{revision.OperationKey}:line:{createdEntries.Count + 1}";
            adjustment.ActualRunId = run.Id;
            adjustment.ActualRunRevisionId = revision.Id;
            adjustment.Source = $"Actual Run #{run.Id}";
            adjustment.Reason = operationType;
            dbContext.RoomInventoryAdjustments.Add(adjustment);
            await dbContext.SaveChangesAsync(cancellationToken);

            var entry = new BinsRunEntry
            {
                ReceiptId = null,
                SourceInventoryAdjustmentId = item.Snapshot.InventoryAdjustmentId,
                InventoryAdjustmentId = adjustment.Id,
                WarehouseId = item.Snapshot.WarehouseId,
                RoomId = item.Snapshot.RoomId,
                CropYear = item.Snapshot.CropYear,
                GrowerLotId = item.Snapshot.GrowerLotId,
                FruitProfileId = item.Snapshot.FruitProfileId,
                GrowerName = item.Snapshot.Grower,
                LotNumber = item.Snapshot.Lot,
                PoolStart = item.Snapshot.PoolStart,
                VarietyCode = item.Snapshot.Variety,
                InventoryStatus = item.Snapshot.InventoryStatus,
                PreviousAvailableBins = canonicalPrevious,
                BinsRun = item.Form.BinsRun,
                NewAvailableBins = canonicalNext,
                Notes = NormalizeOptional(form.Notes),
                RunAt = form.RunAt,
                CreatedByUserId = userId,
                CreatedAt = now,
                ActualRunId = run.Id,
                ActualRunRevisionId = revision.Id,
                TransactionType = ActualRunTransactionTypes.Depletion,
                IsOverdrawOverride = isOverride,
                OverrideAvailableBins = isOverride ? previous : null,
                OverrideRequestedBins = isOverride ? item.Form.BinsRun : null,
                OverrideShortageBins = isOverride ? item.Form.BinsRun - previous : null,
                OverrideReason = isOverride ? approvalReason : null,
                OverrideApprovedByUserId = isOverride ? userId : null,
                OverrideApprovedAt = isOverride ? now : null,
                ReportingFacilityWarehouseId = item.Snapshot.CropYear >= AuthoritativeStartCropYear ? run.RunFacilityWarehouseId : null,
                ReportingFacilityCodeSnapshot = item.Snapshot.CropYear >= AuthoritativeStartCropYear ? run.RunFacilityCodeSnapshot : null,
                ReportingFacilityAssignmentSource = item.Snapshot.CropYear >= AuthoritativeStartCropYear ? run.RunFacilityAssignmentSource : null,
                ReportingFacilityAssignedByUserId = item.Snapshot.CropYear >= AuthoritativeStartCropYear ? userId : null,
                ReportingFacilityAssignedAt = item.Snapshot.CropYear >= AuthoritativeStartCropYear ? now : null,
                ProductionTypeSnapshot = item.Snapshot.ProductionType,
                IsOrganicSnapshot = item.Snapshot.IsOrganic,
                GrowerNumberSnapshot = item.Snapshot.GrowerNumber,
                ReportingCropYearSnapshot = item.Snapshot.CropYear,
                ReportingFruitProfileIdSnapshot = item.Snapshot.FruitProfileId,
                ReportingVarietyCodeSnapshot = item.Snapshot.Variety
            };
            entry.InventoryAdjustment = adjustment;
            dbContext.BinsRunEntries.Add(entry);
            await dbContext.SaveChangesAsync(cancellationToken);
            if (roomTreatmentService is not null)
            {
                // Multiple Actual Run lines can consume different treatment segments from the
                // same canonical inventory identity. Materialization must see the balance
                // immediately before this line, not the stale pre-run snapshot, or a later line
                // can recreate bins already consumed by an earlier line.
                var ledgerSnapshot = ToLedgerSnapshot(item.Snapshot) with
                {
                    CurrentBins = canonicalPrevious
                };
                entry.TreatmentStateSnapshot = item.Treatment.TreatmentState;
                entry.TreatmentSignatureSnapshot = item.Treatment.TreatmentSignature;
                entry.TreatmentSummarySnapshot = item.Treatment.Label;
                var lineage = await roomTreatmentService.MoveSelectedAsync(
                    ledgerSnapshot,
                    item.Treatment.TreatmentSignature,
                    item.Treatment.SegmentId,
                    item.Treatment.ReceiptId,
                    item.Form.BinsRun,
                    null,
                    null,
                    $"actualrun:{revision.OperationKey}:{entry.Id}:treatment",
                    TreatmentLineageMovementTypes.BinsRun,
                    null,
                    null,
                    entry.Id,
                    form.RunAt,
                    userId,
                    cancellationToken);
                if (!lineage.Success) return lineage.Error;
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            createdEntries.Add(entry);
        }

        run.RunAt = form.RunAt;
        run.Notes = NormalizeOptional(form.Notes);
        run.CurrentRevisionNumber = revision.RevisionNumber;
        run.UpdatedByUserId = userId;
        run.UpdatedAt = now;
        if (operationType == ActualRunRevisionTypes.Edit)
        {
            run.ConcurrencyVersion++;
        }

        if (approvedOverride is not null)
        {
            approvedOverride.Status = ActualRunOverrideStatuses.Approved;
            approvedOverride.ApprovedByUserId = userId;
            approvedOverride.ApprovedAt = now;
            approvedOverride.ApprovalReason = approvalReason;
        }

        var expectation = await RunExpectations.CreateFrozenAsync(
            run,
            revision,
            createdEntries,
            userId.Value,
            now,
            cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await AddActualRunAuditAsync(operationType, run, revision, userId.Value, new
        {
            Lines = resolved.Select(x => new
            {
                x.Snapshot.RoomId,
                x.Snapshot.Lot,
                x.Snapshot.Variety,
                Available = x.EffectiveAvailable,
                Requested = x.Form.BinsRun,
                Result = x.EffectiveAvailable - x.Form.BinsRun
            }),
            OverdrawApproved = approvedOverride is not null,
            OverrideRequestId = approvedOverride?.Id,
            OverrideReason = approvalReason,
            CorrectionReason = revision.Reason,
            RunExpectationId = expectation.Id,
            RunExpectationVersion = expectation.CalculationVersion,
            RunFacility = facilityResolution.Code,
            RunFacilityAssignmentSource = facilityResolution.AssignmentSource,
            SalesDesk = resolvedSalesDesk?.Name ?? (facilityResolution.Code == EmploymentFacilities.Ebs ? "N/A" : "Unassigned")
        });
        if (operationType == ActualRunRevisionTypes.Create && resolvedSalesDesk is not null)
        {
            dbContext.AuditLogs.Add(new AuditLog
            {
                Action = "ActualRunSalesDeskAssigned",
                EntityName = nameof(ActualRun),
                EntityKey = run.Id.ToString(),
                UserId = userId,
                AfterValuesJson = JsonSerializer.Serialize(new
                {
                    run.SalesDeskId,
                    SalesDesk = run.SalesDeskNameSnapshot,
                    Reason = "Selected while recording the WP Actual Run",
                    InventoryDelta = 0,
                    TreatmentDelta = 0,
                    RunQuantityDelta = 0
                }),
                SourceApplication = SourceApplication,
                CreatedAt = now
            });
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        await InventoryInvariant.ValidateBeforeCommitAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return null;
    }

    private async Task<bool> HasActualRunLineChangesAsync(
        long actualRunId,
        IReadOnlyList<ActualRunLineForm> submittedLines,
        CancellationToken cancellationToken)
    {
        var activeEntries = await dbContext.BinsRunEntries.AsNoTracking()
            .Where(x => x.ActualRunId == actualRunId
                && x.TransactionType == ActualRunTransactionTypes.Depletion
                && !x.IsReversed)
            .Select(x => new
            {
                x.Id,
                x.InventoryAdjustmentId,
                x.WarehouseId,
                x.RoomId,
                x.CropYear,
                x.LotNumber,
                Variety = x.VarietyCode ?? "",
                x.FruitProfileId,
                x.GrowerLotId,
                TreatmentSignature = x.TreatmentSignatureSnapshot ?? "",
                x.BinsRun
            })
            .ToListAsync(cancellationToken);
        if (dbContext.CanonicalInventoryEnabled)
        {
            if (submittedLines.Any(l => l.PackingMode is "Manual" or "Automatic" or "Legacy"
                && l.Allocation != null && (l.Allocation.Values.Any(n => n < 0) || l.Allocation.Values.Sum(n => (long)n) != l.BinsRun)))
                return true;
            var packing = await InventoryEvidenceLoader.ReadPackingAsync(dbContext, activeEntries.Select(e => e.InventoryAdjustmentId), cancellationToken);
            foreach (var entry in activeEntries)
            {
                var key = LedgerInventoryKey(entry.WarehouseId, entry.RoomId, entry.CropYear, entry.LotNumber, entry.Variety, entry.FruitProfileId, entry.GrowerLotId);
                var method = packing.TryGetValue(entry.InventoryAdjustmentId, out var saved) ? saved.Method : "Legacy";
                if (submittedLines.Any(l => l.InventoryKey == key && (l.PackingMode ?? "Legacy") != method)) return true;
            }
        }
        var entryIds = activeEntries.Select(x => x.Id).ToList();
        var sourceSegmentRows = await dbContext.TreatmentLineageMovements.AsNoTracking()
            .Where(x => x.BinsRunEntryId != null
                && entryIds.Contains(x.BinsRunEntryId.Value)
                && x.MovementType == TreatmentLineageMovementTypes.BinsRun)
            .Select(x => new { BinsRunEntryId = x.BinsRunEntryId!.Value, x.SourceSegmentId })
            .ToListAsync(cancellationToken);
        var sourceSegments = sourceSegmentRows
            .GroupBy(x => x.BinsRunEntryId)
            .ToDictionary(
                x => x.Key,
                x => x.Select(y => y.SourceSegmentId).Distinct().ToList() is { Count: 1 } ids ? ids[0] : null);

        var existing = activeEntries.Select(x =>
                $"{LedgerInventoryKey(x.WarehouseId, x.RoomId, x.CropYear, x.LotNumber, x.Variety, x.FruitProfileId, x.GrowerLotId)}|{x.TreatmentSignature}|{(dbContext.CanonicalInventoryEnabled ? null : sourceSegments.GetValueOrDefault(x.Id))}|{x.BinsRun}")
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var submitted = submittedLines.SelectMany(x => x.PackingMode != null && x.Allocation is { Count: > 0 } split
            && split.All(g => g.Value >= 0) && split.Sum(g => (long)g.Value) == x.BinsRun
                ? split.Where(g => g.Value > 0).Select(g => new ActualRunLineForm { InventoryKey = x.InventoryKey, TreatmentSignature = g.Key, BinsRun = g.Value })
                : new[] { x })
            .Where(x => !string.IsNullOrWhiteSpace(x.InventoryKey) || x.BinsRun != 0)
            .Select(x => $"{x.InventoryKey.Trim()}|{x.TreatmentSignature.Trim()}|{(dbContext.CanonicalInventoryEnabled ? null : x.TreatmentSegmentId)}|{x.BinsRun}")
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return !existing.SequenceEqual(submitted, StringComparer.OrdinalIgnoreCase);
    }

    private async Task ReverseEntriesAsync(
        ActualRun run,
        ActualRunRevision revision,
        IReadOnlyList<BinsRunEntry> entries,
        int userId,
        string reason,
        CancellationToken cancellationToken)
    {
        var roomIds = entries.Select(x => x.RoomId).Distinct().ToList();
        var warehouseId = entries.Select(x => x.WarehouseId).Distinct().SingleOrDefault();
        var snapshots = await GetCurrentInventorySnapshotsForRoomsAsync(warehouseId, roomIds, null, cancellationToken);
        foreach (var entry in entries)
        {
            if (entry.IsReversed)
            {
                continue;
            }
            if (await dbContext.BinsRunEntries.AsNoTracking().AnyAsync(x => x.ReversesBinsRunEntryId == entry.Id, cancellationToken))
            {
                throw new InvalidOperationException($"Bins Run entry #{entry.Id} has already been reversed.");
            }
            var identityError = await InventoryIdentityWriteGuard.RejectSupersededAsync(
                dbContext, entry.CropYear, entry.GrowerLotId, entry.FruitProfileId,
                $"Actual Run #{run.Id} reversal", cancellationToken);
            if (identityError is not null) throw new InvalidOperationException(identityError);

            var snapshot = snapshots.Single(x => SameInventory(entry, x));
            var previous = snapshot.CurrentBins;
            var next = previous + entry.BinsRun;
            var adjustment = CreateReversalAdjustment(snapshot, entry, previous, next, userId, DateTimeOffset.UtcNow, reason);
            adjustment.InventoryInvariantVersion = InventoryDeductionInvariantService.CurrentVersion;
            adjustment.InventoryOperationKey = $"actualrun:{revision.OperationKey}:reversal:{entry.Id}";
            adjustment.ActualRunId = run.Id;
            adjustment.ActualRunRevisionId = revision.Id;
            adjustment.Source = $"Actual Run #{run.Id} reversal";
            adjustment.Reason = reason;
            dbContext.RoomInventoryAdjustments.Add(adjustment);
            await dbContext.SaveChangesAsync(cancellationToken);

            var reversal = new BinsRunEntry
            {
                ReceiptId = null,
                SourceInventoryAdjustmentId = entry.SourceInventoryAdjustmentId,
                InventoryAdjustmentId = adjustment.Id,
                WarehouseId = entry.WarehouseId,
                RoomId = entry.RoomId,
                CropYear = entry.CropYear,
                GrowerLotId = entry.GrowerLotId,
                FruitProfileId = entry.FruitProfileId,
                GrowerName = entry.GrowerName,
                LotNumber = entry.LotNumber,
                PoolStart = entry.PoolStart,
                VarietyCode = entry.VarietyCode,
                InventoryStatus = entry.InventoryStatus,
                PreviousAvailableBins = previous,
                BinsRun = entry.BinsRun,
                NewAvailableBins = next,
                Notes = reason,
                RunAt = DateTimeOffset.UtcNow,
                CreatedByUserId = userId,
                CreatedAt = DateTimeOffset.UtcNow,
                ActualRunId = run.Id,
                ActualRunRevisionId = revision.Id,
                TransactionType = ActualRunTransactionTypes.Reversal,
                ReversesBinsRunEntryId = entry.Id,
                ReportingFacilityWarehouseId = entry.ReportingFacilityWarehouseId,
                ReportingFacilityCodeSnapshot = entry.ReportingFacilityCodeSnapshot,
                ReportingFacilityAssignmentSource = entry.ReportingFacilityAssignmentSource,
                ReportingFacilityAssignedByUserId = entry.ReportingFacilityAssignedByUserId,
                ReportingFacilityAssignedAt = entry.ReportingFacilityAssignedAt,
                ProductionTypeSnapshot = entry.ProductionTypeSnapshot,
                IsOrganicSnapshot = entry.IsOrganicSnapshot,
                GrowerNumberSnapshot = entry.GrowerNumberSnapshot,
                ReportingCropYearSnapshot = entry.ReportingCropYearSnapshot,
                ReportingFruitProfileIdSnapshot = entry.ReportingFruitProfileIdSnapshot,
                ReportingVarietyCodeSnapshot = entry.ReportingVarietyCodeSnapshot
                ,
                TreatmentStateSnapshot = entry.TreatmentStateSnapshot
                ,
                TreatmentSignatureSnapshot = entry.TreatmentSignatureSnapshot
                ,
                TreatmentSummarySnapshot = entry.TreatmentSummarySnapshot
            };
            reversal.InventoryAdjustment = adjustment;
            dbContext.BinsRunEntries.Add(reversal);
            entry.IsReversed = true;
            entry.ReversedAt = DateTimeOffset.UtcNow;
            entry.ReversedByUserId = userId;
            entry.ReverseReason = reason;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            await dbContext.SaveChangesAsync(cancellationToken);

            if (roomTreatmentService is not null)
            {
                var lineage = await roomTreatmentService.ReverseMovementsAsync(
                    $"actualrun:{revision.OperationKey}:{entry.Id}:treatment-reversal",
                    TreatmentLineageMovementTypes.BinsRunReversal,
                    null,
                    null,
                    entry.Id,
                    DateTimeOffset.UtcNow,
                    userId,
                    cancellationToken);
                if (!lineage.Success) throw new InvalidOperationException(lineage.Error);
            }

            snapshots = snapshots
                .Select(x => SameInventory(entry, x) ? x with { CurrentBins = next } : x)
                .ToList();
        }
    }

    private async Task LinkProjectionSourceAsync(
        long? projectionId,
        long? sourceId,
        BinsRunEntry entry,
        int userId,
        CancellationToken cancellationToken)
    {
        if (projectionId is null || sourceId is null)
        {
            return;
        }

        var source = await dbContext.RunProjectionSources
            .Include(x => x.RunProjection)
            .SingleOrDefaultAsync(x => x.Id == sourceId.Value && x.RunProjectionId == projectionId.Value, cancellationToken);
        if (source is null)
        {
            throw new InvalidOperationException("The selected projection source was not found.");
        }
        if (source.SourceType != RunProjectionSourceTypes.Inventory)
        {
            throw new InvalidOperationException("Only an inventory projection source can be linked to an Actual Run.");
        }

        source.ActualBinsRunEntryId = entry.Id;
        source.UpdatedAt = DateTimeOffset.UtcNow;
        source.RunProjection.UpdatedAt = DateTimeOffset.UtcNow;
        source.RunProjection.UpdatedByUserId = userId;
        source.RunProjection.ConcurrencyVersion++;
    }

    private async Task<string?> SaveNewBalanceAsync(long? entryId, BinsRunForm form, ClaimsPrincipal user, string auditAction, CancellationToken cancellationToken)
    {
        if (dbContext.CanonicalInventoryEnabled) return await SaveCanonicalLegacyRunAsync(entryId, form, user, cancellationToken);
        if (form.BinsRun <= 0)
        {
            return "Bins run must be greater than zero.";
        }

        if (string.IsNullOrWhiteSpace(form.InventoryKey))
        {
            return "Select available inventory.";
        }
        if (entryId is null && (form.RunProjectionId is not null || form.RunProjectionSourceId is not null))
        {
            return "Planning Projections cannot be converted into operational inventory deductions. Record an independent Actual Run from exact room-lot balances.";
        }

        await using var transaction = await BeginTransactionIfSupportedAsync(cancellationToken);
        BinsRunEntry? existing = null;
        RunProjection? linkedProjection = null;
        RunProjectionSource? linkedProjectionSource = null;
        if (entryId is long id)
        {
            existing = await dbContext.BinsRunEntries.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
            if (existing is null) return "Bins Run entry was not found.";
            if (existing.IsReversed) return "Reversed Bins Run entries cannot be edited.";
            if (existing.IsReconciled) return "This Bins Run is locked by finalized packout reconciliation. Reopen the actual run before editing it.";
        }
        else if (form.RunProjectionId is not null || form.RunProjectionSourceId is not null)
        {
            if (form.RunProjectionId is null || form.RunProjectionSourceId is null)
            {
                return "Both the projection and projection source are required when recording from a plan.";
            }

            linkedProjection = await dbContext.RunProjections
                .Include(x => x.Sources)
                .SingleOrDefaultAsync(x => x.Id == form.RunProjectionId.Value, cancellationToken);
            linkedProjectionSource = linkedProjection?.Sources.SingleOrDefault(x => x.Id == form.RunProjectionSourceId.Value);
            if (linkedProjection is null || linkedProjectionSource is null)
            {
                return "The selected projection source was not found.";
            }
            if (linkedProjection.IsDeleted)
            {
                return "A deleted projection cannot be converted to an actual run.";
            }
            if (linkedProjection.IsLocked)
            {
                return "This projection is locked by an actual packout reconciliation.";
            }
            if (!RunProjectionStatuses.Editable.Contains(linkedProjection.Status, StringComparer.OrdinalIgnoreCase))
            {
                return $"A {linkedProjection.Status} projection cannot be converted to an actual run.";
            }
            if (linkedProjection.ProjectionMode != RunProjectionModes.Inventory)
            {
                return "A Preharvest projection cannot create an actual Bins Run. Create and map an Inventory projection first.";
            }
            if (linkedProjectionSource.SourceType != RunProjectionSourceTypes.Inventory
                || string.IsNullOrWhiteSpace(linkedProjectionSource.InventoryKey))
            {
                return "A planning-only Field Sample source must be mapped to real inventory before an actual run can be recorded.";
            }
            if (linkedProjectionSource.ActualBinsRunEntryId is not null)
            {
                return "This projection source is already linked to an actual Bins Run.";
            }
            if (!string.Equals(linkedProjectionSource.InventoryKey, form.InventoryKey, StringComparison.OrdinalIgnoreCase))
            {
                return "The actual-run inventory must match the selected projection source.";
            }
        }

        var snapshot = await GetCurrentInventoryByKeyAsync(form.InventoryKey, cancellationToken);
        if (snapshot is null)
        {
            return "Selected inventory is no longer available in this room.";
        }
        var sealError = await RoomMovementSealGuard.ValidateAsync(dbContext, [snapshot.RoomId], [], BusinessTime, cancellationToken);
        if (sealError is not null) return sealError;

        if (form.RoomId is not null && snapshot.RoomId != form.RoomId)
        {
            return "Selected inventory does not belong to the selected room.";
        }

        if (form.WarehouseId is not null && snapshot.WarehouseId != form.WarehouseId)
        {
            return "Selected inventory does not belong to the selected facility.";
        }
        if (snapshot.CropYear is null)
        {
            return "Crop year is required before Bins Run inventory can be recorded.";
        }
        var isAuthoritative = snapshot.CropYear.Value >= AuthoritativeStartCropYear;
        if (isAuthoritative && (snapshot.FruitProfileId is null
            || string.IsNullOrWhiteSpace(snapshot.Variety)
            || string.IsNullOrWhiteSpace(snapshot.ProductionType)
            || snapshot.IsOrganic is null
            || string.IsNullOrWhiteSpace(snapshot.GrowerNumber)))
        {
            return $"Crop {snapshot.CropYear} Bins Run entries require canonical variety, production type, Organic/Conventional status, and an authoritative receipt grower number.";
        }
        if (linkedProjection is not null
            && (linkedProjection.FacilityWarehouseId is null
                || linkedProjection.FacilityWarehouseId != snapshot.WarehouseId))
        {
            return "The actual-run inventory must belong to the projection's assigned WP or EBS facility.";
        }

        var effectiveAvailable = snapshot.CurrentBins + (existing is null ? 0 : existing.BinsRun);
        if (existing is null && form.ExpectedAvailableBins > 0 && snapshot.CurrentBins != form.ExpectedAvailableBins)
        {
            return $"Available quantity changed before save. {snapshot.CurrentBins} bins are available now.";
        }

        if (form.BinsRun > effectiveAvailable)
        {
            return $"Cannot run {form.BinsRun} bins because only {effectiveAvailable} bins are currently available.";
        }

        var userId = await CurrentUserIdAsync(user, cancellationToken);
        var legacyFacility = await ResolveLegacyReportingFacilityAsync(
            userId,
            user,
            existing,
            form.RunAt,
            isAuthoritative,
            cancellationToken);
        if (legacyFacility.Error is not null)
        {
            return legacyFacility.Error;
        }
        var newAvailable = effectiveAvailable - form.BinsRun;
        var operationKey = string.IsNullOrWhiteSpace(form.OperationKey)
            ? Guid.NewGuid().ToString("N")
            : form.OperationKey.Trim();
        object? before = existing is null ? null : EntrySnapshot(existing);
        if (existing is not null)
        {
            var reversalAdjustment = CreateReversalAdjustment(
                snapshot,
                existing,
                snapshot.CurrentBins,
                effectiveAvailable,
                userId,
                DateTimeOffset.UtcNow,
                $"Revision of Bins Run #{existing.Id}");
            reversalAdjustment.InventoryInvariantVersion = InventoryDeductionInvariantService.CurrentVersion;
            reversalAdjustment.InventoryOperationKey = $"binsrun:{operationKey}:reversal:{existing.Id}";
            dbContext.RoomInventoryAdjustments.Add(reversalAdjustment);
            await dbContext.SaveChangesAsync(cancellationToken);
            dbContext.BinsRunEntries.Add(CopyAsReversal(
                existing,
                reversalAdjustment,
                snapshot.CurrentBins,
                effectiveAvailable,
                userId,
                "Bins Run revision"));
            existing.IsReversed = true;
            existing.ReversedAt = DateTimeOffset.UtcNow;
            existing.ReversedByUserId = userId;
            existing.ReverseReason = "Replaced by a corrected Bins Run revision.";
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            if (roomTreatmentService is not null)
            {
                var restoreLineage = await roomTreatmentService.ReverseMovementsAsync(
                    $"binsrun:{operationKey}:{existing.Id}:treatment-reversal",
                    TreatmentLineageMovementTypes.BinsRunReversal,
                    null,
                    null,
                    existing.Id,
                    DateTimeOffset.UtcNow,
                    userId,
                    cancellationToken);
                if (!restoreLineage.Success) return restoreLineage.Error;
            }
        }

        var adjustment = CreateAdjustment(snapshot, -form.BinsRun, effectiveAvailable, newAvailable, AdjustmentType, userId, form.RunAt, form.Notes);
        adjustment.InventoryInvariantVersion = InventoryDeductionInvariantService.CurrentVersion;
        adjustment.InventoryOperationKey = $"binsrun:{operationKey}:depletion";
        dbContext.RoomInventoryAdjustments.Add(adjustment);
        await dbContext.SaveChangesAsync(cancellationToken);

        var entry = new BinsRunEntry
        {
            ReceiptId = snapshot.ReceiptId,
            SourceInventoryAdjustmentId = snapshot.InventoryAdjustmentId,
            InventoryAdjustmentId = adjustment.Id,
            InventoryAdjustment = adjustment,
            WarehouseId = snapshot.WarehouseId,
            RoomId = snapshot.RoomId,
            CropYear = snapshot.CropYear,
            GrowerLotId = snapshot.GrowerLotId,
            FruitProfileId = snapshot.FruitProfileId,
            GrowerName = snapshot.Grower,
            LotNumber = snapshot.Lot,
            PoolStart = snapshot.PoolStart,
            VarietyCode = snapshot.Variety,
            InventoryStatus = snapshot.InventoryStatus,
            PreviousAvailableBins = effectiveAvailable,
            BinsRun = form.BinsRun,
            NewAvailableBins = newAvailable,
            Notes = string.IsNullOrWhiteSpace(form.Notes) ? null : form.Notes.Trim(),
            RunAt = form.RunAt,
            CreatedByUserId = userId,
            CreatedAt = DateTimeOffset.UtcNow,
            TransactionType = ActualRunTransactionTypes.Legacy,
            ReportingFacilityWarehouseId = legacyFacility.WarehouseId,
            ReportingFacilityCodeSnapshot = legacyFacility.Code,
            ReportingFacilityAssignmentSource = legacyFacility.AssignmentSource,
            ReportingFacilityAssignedByUserId = legacyFacility.WarehouseId is null ? null : userId,
            ReportingFacilityAssignedAt = legacyFacility.WarehouseId is null ? null : DateTimeOffset.UtcNow,
            ProductionTypeSnapshot = snapshot.ProductionType,
            IsOrganicSnapshot = snapshot.IsOrganic,
            GrowerNumberSnapshot = snapshot.GrowerNumber,
            ReportingCropYearSnapshot = snapshot.CropYear,
            ReportingFruitProfileIdSnapshot = snapshot.FruitProfileId,
            ReportingVarietyCodeSnapshot = snapshot.Variety
        };
        dbContext.BinsRunEntries.Add(entry);

        await dbContext.SaveChangesAsync(cancellationToken);
        if (roomTreatmentService is not null)
        {
            var selections = await roomTreatmentService.GetSelectionsAsync(ToLedgerSnapshot(snapshot), cancellationToken);
            var selectedTreatment = ResolveTreatmentSelection(
                selections,
                form.TreatmentSegmentId,
                form.TreatmentSignature,
                x => x.SegmentId,
                x => x.TreatmentSignature);
            if (selectedTreatment is null) return "This room-lot has multiple treatment histories. Select the exact segment being packed.";
            entry.TreatmentStateSnapshot = selectedTreatment.TreatmentState;
            entry.TreatmentSignatureSnapshot = selectedTreatment.TreatmentSignature;
            entry.TreatmentSummarySnapshot = selectedTreatment.Label;
            var lineage = await roomTreatmentService.MoveSelectedAsync(
                ToLedgerSnapshot(snapshot), selectedTreatment.TreatmentSignature, selectedTreatment.SegmentId, selectedTreatment.ReceiptId, form.BinsRun,
                null, null, $"binsrun:{operationKey}:{entry.Id}:treatment",
                TreatmentLineageMovementTypes.BinsRun, null, null, entry.Id, form.RunAt, userId, cancellationToken);
            if (!lineage.Success) return lineage.Error;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        if (linkedProjection is not null && linkedProjectionSource is not null)
        {
            var previousStatus = linkedProjection.Status;
            var previousActualBinsRunEntryId = linkedProjectionSource.ActualBinsRunEntryId;
            linkedProjectionSource.ActualBinsRunEntryId = entry.Id;
            linkedProjectionSource.UpdatedAt = DateTimeOffset.UtcNow;
            if (linkedProjection.Sources.All(x => x.SourceType == RunProjectionSourceTypes.Inventory && x.ActualBinsRunEntryId is not null))
            {
                linkedProjection.Status = RunProjectionStatuses.Converted;
                linkedProjection.IsLocked = true;
                linkedProjection.LockedAt = DateTimeOffset.UtcNow;
                linkedProjection.LockedByUserId = userId;
            }
            linkedProjection.UpdatedAt = DateTimeOffset.UtcNow;
            linkedProjection.ConcurrencyVersion++;
            linkedProjection.UpdatedByUserId = userId;
            dbContext.AuditLogs.Add(new AuditLog
            {
                Action = "ConvertSourceToActualRun",
                EntityName = nameof(RunProjection),
                EntityKey = linkedProjection.Id.ToString(),
                UserId = userId,
                BeforeValuesJson = JsonSerializer.Serialize(new { Status = previousStatus, ActualBinsRunEntryId = previousActualBinsRunEntryId }),
                AfterValuesJson = JsonSerializer.Serialize(new
                {
                    linkedProjection.Status,
                    ActualBinsRunEntryId = entry.Id,
                    linkedProjection.IsLocked,
                    linkedProjection.LockedAt
                }),
                SourceApplication = SourceApplication,
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
        await AddAuditAsync(auditAction, entry, userId, before, EntrySnapshot(entry), cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
        await InventoryInvariant.ValidateBeforeCommitAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return null;
    }

    private async Task<IReadOnlyList<BinsRunInventoryOptionViewModel>> BuildAvailableInventoryOptionsAsync(
        IReadOnlyList<InventorySnapshot> snapshots,
        IReadOnlyDictionary<string, LotSampleDistribution> sampleData,
        IReadOnlyList<BinsRunEntry> activeActualRunEntries,
        CancellationToken cancellationToken, long? correctingLegacyEntryId = null, DateTimeOffset? packingAt = null)
    {
        if (dbContext.CanonicalInventoryEnabled)
            return await BuildCanonicalRunOptionsAsync(snapshots, sampleData, cancellationToken, activeActualRunEntries.FirstOrDefault()?.ActualRunId, correctingLegacyEntryId, packingAt);
        var options = new List<BinsRunInventoryOptionViewModel>();
        var roomIds = snapshots.Select(x => x.RoomId).Distinct().ToList();
        var sealedRoomIds = await dbContext.Rooms.AsNoTracking()
            .Where(x => roomIds.Contains(x.Id) && x.IsSealed && (x.SealedAt == null || x.SealedAt <= BusinessTime.UtcNow))
            .Select(x => x.Id)
            .ToHashSetAsync(cancellationToken);
        var treatmentSelections = await BuildActualRunCorrectionTreatmentPlanAsync(snapshots, activeActualRunEntries, cancellationToken);
        foreach (var x in snapshots
            .OrderBy(x => x.Facility)
            .ThenBy(x => x.Room)
            .ThenBy(x => x.Grower)
            .ThenBy(x => x.Variety)
            .ThenBy(x => x.Lot))
        {
            sampleData.TryGetValue(QcIdentityKey(x), out var distribution);
            var ledgerSnapshot = ToLedgerSnapshot(x);
            if (!treatmentSelections.TryGetValue(RoomTreatmentService.SelectionLookupKey(ledgerSnapshot), out var segments))
            {
                continue;
            }
            foreach (var segment in segments)
            {
                options.Add(new BinsRunInventoryOptionViewModel(
                x.InventoryKey,
                x.ReceiptId,
                x.InventoryAdjustmentId,
                x.WarehouseId,
                x.RoomId,
                $"{x.Grower} - {x.Variety} - {x.Lot} - {segment.Label} - {segment.CurrentBins} bins available",
                x.Grower,
                x.Lot,
                x.Variety,
                $"{x.Facility} / {x.Room}",
                    segment.CurrentBins,
                    distribution is null || distribution.GradePercentages.Count == 0 ? "No grade data" : FormatGradeSummary(distribution.GradePercentages),
                    x.ReceiptDate,
                    x.FruitProfileId,
                    x.FruitType,
                    x.CanonicalOrchardBlockId,
                    x.CropYear,
                    x.ProductionType,
                    x.Facility,
                    x.Room,
                    x.GrowerLotId,
                    x.ReceiptReference ?? $"Ledger adjustment #{x.InventoryAdjustmentId}",
                    segment.TreatmentSignature,
                    segment.Label,
                    x.GrowerNumber ?? "",
                    sealedRoomIds.Contains(x.RoomId),
                    segment.SegmentId,
                    segment.ReceiptId,
                    segment.IsAvailable,
                    segment.UnavailableReason));
            }
        }
        return options;
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<TreatmentSegmentSelection>>> BuildActualRunCorrectionTreatmentPlanAsync(
        IReadOnlyList<InventorySnapshot> snapshots,
        IReadOnlyList<BinsRunEntry> activeEntries,
        CancellationToken cancellationToken)
    {
        var ledgerSnapshots = snapshots.Select(ToLedgerSnapshot).ToList();
        var restorationSources = activeEntries.Select(entry =>
            {
                var snapshot = snapshots.SingleOrDefault(x => SameInventory(entry, x));
                return snapshot is null
                    ? null
                    : new ActualRunTreatmentRestorationSource(
                        entry.Id,
                        ToLedgerSnapshot(snapshot),
                        entry.TreatmentSignatureSnapshot ?? "",
                        entry.TreatmentStateSnapshot ?? TreatmentLineageStates.Untreated,
                        entry.TreatmentSummarySnapshot ?? "No recorded treatment history",
                        entry.BinsRun);
            })
            .Where(x => x is not null)
            .Cast<ActualRunTreatmentRestorationSource>()
            .ToList();

        if (roomTreatmentService is not null)
        {
            return await roomTreatmentService.GetActualRunCorrectionSelectionsAsync(
                ledgerSnapshots,
                restorationSources,
                cancellationToken);
        }

        return ledgerSnapshots.ToDictionary(
            RoomTreatmentService.SelectionLookupKey,
            snapshot =>
            {
                var restored = restorationSources
                    .Where(x => RoomTreatmentService.SelectionLookupKey(x.Snapshot) == RoomTreatmentService.SelectionLookupKey(snapshot))
                    .Sum(x => x.Bins);
                return (IReadOnlyList<TreatmentSegmentSelection>)
                [
                    new TreatmentSegmentSelection(
                        RoomTreatmentService.IdentityKey(snapshot),
                        "",
                        TreatmentLineageStates.Untreated,
                        snapshot.CurrentBins + restored,
                        "Untreated")
                ];
            },
            StringComparer.OrdinalIgnoreCase);
    }

    private async Task<BinsRunRoomSummaryViewModel?> BuildRoomSummaryAsync(
        int roomId,
        IReadOnlyList<InventorySnapshot> currentSnapshots,
        IReadOnlyDictionary<string, LotSampleDistribution> sampleData,
        CancellationToken cancellationToken)
    {
        var room = await dbContext.Rooms.AsNoTracking()
            .Include(x => x.Warehouse)
            .SingleOrDefaultAsync(x => x.Id == roomId, cancellationToken);
        if (room is null)
        {
            return null;
        }

        var roomLots = currentSnapshots.Where(x => x.RoomId == roomId && x.CurrentBins > 0).ToList();
        var projection = BuildProjection(roomLots, sampleData, isSelection: false);
        return new BinsRunRoomSummaryViewModel
        {
            WarehouseId = room.WarehouseId,
            RoomId = room.Id,
            Facility = room.Warehouse.Code,
            Location = string.IsNullOrWhiteSpace(room.SubLocation) ? room.Warehouse.Name : room.SubLocation!,
            RoomName = room.CropQcRoomName ?? room.DisplayName ?? room.Code,
            TotalAvailableBins = roomLots.Sum(x => x.CurrentBins),
            ActiveLotCount = roomLots.Count,
            SizeDistribution = projection.SizeDistribution,
            GradeSummary = projection.GradeSummary,
            SizeDataLotCount = projection.SizeDataLotCount,
            GradeDataLotCount = projection.GradeDataLotCount,
            Projection = projection
        };
    }

    private async Task<IReadOnlyDictionary<string, LotSampleDistribution>> GetLatestSampleDataByLotAsync(IReadOnlyList<InventorySnapshot> currentSnapshots, CancellationToken cancellationToken)
    {
        var targets = currentSnapshots
            .Select(QcIdentity)
            .Where(x => x is not null)
            .Select(x => x!)
            .DistinctBy(x => x.LookupKey)
            .ToList();
        if (targets.Count == 0)
        {
            return new Dictionary<string, LotSampleDistribution>(StringComparer.OrdinalIgnoreCase);
        }

        var candidateQuery = CanonicalQcFruitIdentity.FilterReceiptSamples(
                dbContext.QcSamples.AsNoTracking(),
                targets);
        var samples = await CanonicalQcFruitIdentity.OrderCandidates(
                candidateQuery,
                dbContext.Database.ProviderName)
            .Include(x => x.Receipt)
                .ThenInclude(x => x.FruitProfile)
            .Include(x => x.FruitReadings)
                .ThenInclude(x => x.Grade)
            .Take(CanonicalQcFruitIdentity.CandidateLimit(targets.Count))
            .ToListAsync(cancellationToken);
        var sampleIdentities = samples.ToDictionary(
            x => x.Id,
            x => CanonicalQcFruitIdentity.FromReceipt(x.Receipt!));

        var result = new Dictionary<string, LotSampleDistribution>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            var latest = CanonicalQcFruitIdentity.ResolveLatestUnambiguous(
                target,
                samples,
                sample => sampleIdentities[sample.Id],
                sample => sample.SampleTakenAt,
                sample => sample.Id);
            if (latest is not null)
            {
                result[target.LookupKey] = BuildLotSampleDistribution(latest);
            }
        }

        return result;
    }

    private static LotSampleDistribution BuildLotSampleDistribution(QcSample sample)
    {
        var gradeCounts = sample.FruitReadings
            .Where(x => x.Grade is not null)
            .GroupBy(x => x.Grade!.Code)
            .ToDictionary(x => x.Key, x => x.Count(), StringComparer.OrdinalIgnoreCase);

        return new LotSampleDistribution(
            ProjectionDistributionMath.BuildSizePercentages(sample.FruitReadings),
            Percentages(gradeCounts),
            sample.SampleTakenAt);
    }

    private static IReadOnlyDictionary<string, decimal> Percentages(IReadOnlyDictionary<string, int> counts)
    {
        var total = counts.Values.Sum();
        return total == 0
            ? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            : counts.ToDictionary(x => x.Key, x => x.Value / (decimal)total, StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<BinsRunSizeDistributionPoint> BuildWeightedSizeDistribution(
        IReadOnlyList<InventorySnapshot> roomLots,
        IReadOnlyDictionary<string, LotSampleDistribution> sampleData)
    {
        var sizeData = sampleData.ToDictionary(x => x.Key, x => x.Value.SizeDistribution, StringComparer.OrdinalIgnoreCase);
        return ProjectionDistributionMath.CombineWeightedSizePercentages(
            roomLots,
            sizeData,
            QcIdentityKey,
            lot => lot.CurrentBins);
    }

    private static BinsRunProjectionViewModel BuildProjection(
        IReadOnlyList<InventorySnapshot> lots,
        IReadOnlyDictionary<string, LotSampleDistribution> sampleData,
        bool isSelection)
    {
        var availableBins = lots.Sum(x => x.CurrentBins);
        var sizeRepresentedBins = lots
            .Where(x => sampleData.TryGetValue(QcIdentityKey(x), out var data) && data.SizeDistribution.Percentages.Count > 0)
            .Sum(x => x.CurrentBins);
        var gradeRepresentedBins = lots
            .Where(x => sampleData.TryGetValue(QcIdentityKey(x), out var data) && data.GradePercentages.Count > 0)
            .Sum(x => x.CurrentBins);

        return new BinsRunProjectionViewModel
        {
            IsSelection = isSelection,
            Label = isSelection
                ? $"Projected mix for {lots.Count} selected lot{(lots.Count == 1 ? "" : "s")}"
                : "Room summary",
            LotCount = lots.Count,
            AvailableBins = availableBins,
            SizeDistribution = BuildWeightedSizeDistribution(lots, sampleData),
            GradeSummary = BuildWeightedGradeSummary(lots, sampleData),
            SizeDataLotCount = lots.Count(x => sampleData.TryGetValue(QcIdentityKey(x), out var data) && data.SizeDistribution.Percentages.Count > 0),
            GradeDataLotCount = lots.Count(x => sampleData.TryGetValue(QcIdentityKey(x), out var data) && data.GradePercentages.Count > 0),
            SizeRepresentedBins = sizeRepresentedBins,
            SizeMissingBins = Math.Max(0, availableBins - sizeRepresentedBins),
            SizeCoveragePercent = availableBins <= 0 ? 0m : decimal.Round(sizeRepresentedBins / (decimal)availableBins * 100m, 1),
            SizeUnclassifiedPercent = ProjectionDistributionMath.CombineWeightedUnclassifiedPercent(
                lots,
                sampleData.ToDictionary(x => x.Key, x => x.Value.SizeDistribution, StringComparer.OrdinalIgnoreCase),
                QcIdentityKey,
                lot => lot.CurrentBins),
            GradeRepresentedBins = gradeRepresentedBins,
            GradeMissingBins = Math.Max(0, availableBins - gradeRepresentedBins)
        };
    }

    private static IReadOnlyList<BinsRunGradeSummaryPoint> BuildWeightedGradeSummary(
        IReadOnlyList<InventorySnapshot> roomLots,
        IReadOnlyDictionary<string, LotSampleDistribution> sampleData)
    {
        var estimatedBinsByGrade = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var lot in roomLots)
        {
            if (!sampleData.TryGetValue(QcIdentityKey(lot), out var data))
            {
                continue;
            }

            foreach (var grade in data.GradePercentages)
            {
                estimatedBinsByGrade[grade.Key] = estimatedBinsByGrade.GetValueOrDefault(grade.Key) + lot.CurrentBins * grade.Value;
            }
        }

        return estimatedBinsByGrade
            .Select(x => new BinsRunGradeSummaryPoint(x.Key, x.Value))
            .OrderByDescending(x => x.EstimatedBins)
            .ThenBy(x => x.Grade)
            .ToList();
    }

    private static string FormatGradeSummary(IReadOnlyDictionary<string, decimal> gradePercentages) =>
        string.Join(", ", gradePercentages
            .OrderByDescending(x => x.Value)
            .ThenBy(x => x.Key)
            .Take(3)
            .Select(x => $"{x.Key} {x.Value:P0}"));

    private async Task<InventorySnapshot?> GetCurrentInventoryByKeyAsync(string inventoryKey, CancellationToken cancellationToken)
    {
        if (!TryParseLedgerInventoryKey(inventoryKey, out var warehouseId, out var roomId, out var cropYear, out var lot, out var variety, out var fruitProfileId, out var growerLotId))
        {
            return null;
        }

        return (await GetCurrentInventorySnapshotsForRoomsAsync(warehouseId, [roomId], fruitProfileId, cancellationToken))
            .SingleOrDefault(x => x.CropYear == cropYear
                && string.Equals(x.Lot, lot, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Variety, variety, StringComparison.OrdinalIgnoreCase)
                && (fruitProfileId is null || x.FruitProfileId == fruitProfileId)
                && (growerLotId is null || x.GrowerLotId == growerLotId));
    }

    private async Task<InventorySnapshot?> GetCurrentInventoryByEntryAsync(BinsRunEntry entry, CancellationToken cancellationToken)
    {
        var snapshots = await GetCurrentInventorySnapshotsAsync(entry.WarehouseId, entry.RoomId, cancellationToken);
        return snapshots.SingleOrDefault(x =>
            x.CropYear == entry.CropYear
            && (entry.GrowerLotId is null || x.GrowerLotId == entry.GrowerLotId)
            && (entry.FruitProfileId is null || x.FruitProfileId == entry.FruitProfileId)
            && string.Equals(CurrentStorageLotKey(x.RoomId, x.Lot, x.Variety), CurrentStorageLotKey(entry.RoomId, entry.LotNumber, entry.VarietyCode ?? ""), StringComparison.OrdinalIgnoreCase));
    }

    private async Task<IReadOnlyList<InventorySnapshot>> GetCurrentInventorySnapshotsAsync(int? warehouseId, int? roomId, CancellationToken cancellationToken)
        => await GetCurrentInventorySnapshotsForRoomsAsync(
            warehouseId,
            roomId is null ? null : [roomId.Value],
            null,
            cancellationToken);

    private async Task<IReadOnlyList<InventorySnapshot>> GetCurrentInventorySnapshotsForRoomsAsync(
        int? warehouseId,
        IReadOnlyCollection<int>? roomIds,
        int? fruitProfileId,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var ledgerSnapshots = await RoomInventoryLedger.GetSnapshotsAsync(warehouseId, roomIds, fruitProfileId, cancellationToken);
        var result = ledgerSnapshots.Select(x =>
            new InventorySnapshot(
                LedgerInventoryKey(x.WarehouseId, x.RoomId, x.CropYear, x.Lot, x.Variety, x.FruitProfileId, x.GrowerLotId),
                null,
                x.SourceReference,
                x.LatestAdjustmentId,
                x.WarehouseId,
                x.RoomId,
                x.Facility,
                x.Room,
                x.CropYear,
                x.GrowerLotId,
                x.FruitProfileId,
                x.Grower,
                x.GrowerNumber,
                x.Lot,
                x.PoolStart,
                x.Variety,
                x.FruitType,
                x.ProductionType,
                x.IsOrganic,
                null,
                x.InventoryStatus,
                x.CurrentBins,
                x.LastTransactionAt))
            .ToList();

        stopwatch.Stop();
        logger.LogInformation(
            "Actual Run room inventory loaded from ledger. QueryCount={QueryCount} RowCount={RowCount} WarehouseId={WarehouseId} RoomCount={RoomCount} ElapsedMs={ElapsedMs}",
            2,
            result.Count,
            warehouseId,
            roomIds?.Count ?? 0,
            stopwatch.ElapsedMilliseconds);
        return result;
    }

    private async Task<IReadOnlyList<ActualRunHistoryItemViewModel>> GetActualRunHistoryAsync(
        BinsRunFilterForm filter,
        CancellationToken cancellationToken)
    {
        var runs = await dbContext.ActualRuns.AsNoTracking()
            .Where(x => filter.WarehouseId == null || x.Entries.Any(y => y.WarehouseId == filter.WarehouseId))
            .Where(x => filter.RoomId == null || x.Entries.Any(y => y.RoomId == filter.RoomId))
            .OrderByDescending(x => x.RunAt)
            .ThenByDescending(x => x.Id)
            .Take(50)
            .Select(x => new ActualRunHistoryItemViewModel
            {
                Id = x.Id,
                RunProjectionId = x.RunProjectionId,
                Status = x.Status,
                RevisionNumber = x.CurrentRevisionNumber,
                ConcurrencyVersion = x.ConcurrencyVersion,
                RunAt = x.RunAt,
                Notes = x.Notes,
                CreatedBy = x.CreatedByUser == null ? "" : x.CreatedByUser.DisplayName,
                RunFacilityWarehouseId = x.RunFacilityWarehouseId,
                RunFacility = x.RunFacilityCodeSnapshot ?? (x.RunFacilityWarehouse == null ? "Unresolved" : x.RunFacilityWarehouse.Code),
                SalesDeskId = x.SalesDeskId,
                SalesDesk = x.SalesDeskNameSnapshot ?? (x.SalesDesk == null ? "Unassigned" : x.SalesDesk.Name),
                CreatedAt = x.CreatedAt,
                CanceledAt = x.CanceledAt,
                CancellationReason = x.CancellationReason
            })
            .ToListAsync(cancellationToken);
        if (runs.Count == 0)
        {
            return runs;
        }

        var runIds = runs.Select(x => x.Id).ToList();
        var growerResolver = await (canonicalGrowerService ?? new CanonicalGrowerService(dbContext)).LoadResolutionSetAsync(cancellationToken);
        var lineRows = await dbContext.BinsRunEntries.AsNoTracking()
            .Where(x => x.ActualRunId != null && runIds.Contains(x.ActualRunId.Value))
            .OrderBy(x => x.ActualRunRevisionId)
            .ThenBy(x => x.Id)
            .Select(x => new
            {
                RunId = x.ActualRunId!.Value,
                x.Id,
                x.WarehouseId,
                x.RoomId,
                x.CropYear,
                x.GrowerLotId,
                x.FruitProfileId,
                x.TransactionType,
                Room = x.Room.CropQcRoomName ?? x.Room.DisplayName ?? x.Room.Code,
                Grower = x.GrowerName,
                GrowerNumber = x.GrowerNumberSnapshot ?? x.LotNumber,
                Lot = x.LotNumber,
                Variety = x.VarietyCode ?? "",
                x.PreviousAvailableBins,
                x.BinsRun,
                x.NewAvailableBins,
                x.IsReversed,
                x.IsOverdrawOverride,
                x.OverrideReason,
                x.TreatmentStateSnapshot,
                x.TreatmentSignatureSnapshot,
                x.TreatmentSummarySnapshot
            })
            .ToListAsync(cancellationToken);
        var lineIds = lineRows.Select(x => x.Id).ToList();
        var treatmentSources = await dbContext.TreatmentLineageMovements.AsNoTracking()
            .Where(x => x.BinsRunEntryId != null
                && lineIds.Contains(x.BinsRunEntryId.Value)
                && x.MovementType == TreatmentLineageMovementTypes.BinsRun)
            .Select(x => new { BinsRunEntryId = x.BinsRunEntryId!.Value, x.SourceSegmentId, x.ReceiptId })
            .ToListAsync(cancellationToken);
        var treatmentSourceByLine = treatmentSources
            .GroupBy(x => x.BinsRunEntryId)
            .Where(x => x.Count() == 1)
            .ToDictionary(x => x.Key, x => (x.Single().SourceSegmentId, x.Single().ReceiptId));
        var lines = lineRows.Select(x => new
        {
            x.RunId,
            Line = new ActualRunHistoryLineViewModel
            {
                Id = x.Id,
                InventoryKey = LedgerInventoryKey(x.WarehouseId, x.RoomId, x.CropYear, x.Lot, x.Variety, x.FruitProfileId, x.GrowerLotId),
                RoomId = x.RoomId,
                CropYear = x.CropYear,
                GrowerLotId = x.GrowerLotId,
                FruitProfileId = x.FruitProfileId,
                TransactionType = x.TransactionType,
                Room = x.Room,
                Grower = growerResolver.DisplayName(x.Grower, x.GrowerNumber),
                GrowerNumber = x.GrowerNumber,
                Lot = x.Lot,
                Variety = x.Variety,
                PreviousAvailableBins = x.PreviousAvailableBins,
                BinsRun = x.BinsRun,
                NewAvailableBins = x.NewAvailableBins,
                IsReversed = x.IsReversed,
                IsOverdrawOverride = x.IsOverdrawOverride,
                OverrideReason = x.OverrideReason,
                TreatmentState = x.TreatmentStateSnapshot ?? TreatmentLineageStates.Untreated,
                TreatmentSignature = x.TreatmentSignatureSnapshot ?? "",
                TreatmentSummary = x.TreatmentSummarySnapshot ?? "No recorded treatment history",
                TreatmentSegmentId = treatmentSourceByLine.GetValueOrDefault(x.Id).SourceSegmentId,
                TreatmentReceiptId = treatmentSourceByLine.GetValueOrDefault(x.Id).ReceiptId
            }
        }).ToList();
        var byRun = lines.GroupBy(x => x.RunId).ToDictionary(x => x.Key, x => (IReadOnlyList<ActualRunHistoryLineViewModel>)x.Select(y => y.Line).ToList());
        foreach (var run in runs)
        {
            run.Lines = byRun.GetValueOrDefault(run.Id) ?? [];
        }
        return runs;
    }

    private async Task<IReadOnlyList<ActualRunOverrideRequestViewModel>> GetPendingOverrideRequestsAsync(
        BinsRunFilterForm filter,
        CancellationToken cancellationToken)
    {
        var requests = await dbContext.ActualRunOverrideRequests.AsNoTracking()
            .Where(x => x.Status == ActualRunOverrideStatuses.Pending)
            .Where(x => filter.WarehouseId == null || x.Lines.Any(y => y.WarehouseId == filter.WarehouseId))
            .OrderBy(x => x.RequestedAt)
            .Take(50)
            .Select(x => new ActualRunOverrideRequestViewModel
            {
                Id = x.Id,
                ActualRunId = x.ActualRunId,
                OperationType = x.OperationType,
                RequestedBy = x.RequestedByUser.DisplayName,
                RequestedAt = x.RequestedAt,
                Lines = x.Lines.OrderBy(y => y.RoomId).ThenBy(y => y.LotNumber).Select(y => new ActualRunOverrideLineViewModel
                {
                    Room = y.Room.CropQcRoomName ?? y.Room.DisplayName ?? y.Room.Code,
                    Lot = y.LotNumber,
                    Variety = y.VarietyCode,
                    AvailableBins = y.AvailableBins,
                    RequestedBins = y.RequestedBins,
                    ShortageBins = y.ShortageBins
                }).ToList()
            })
            .ToListAsync(cancellationToken);
        return requests;
    }

    private Task AddActualRunAuditAsync(string action, ActualRun run, ActualRunRevision revision, int userId, object details)
    {
        dbContext.AuditLogs.Add(new AuditLog
        {
            Action = action,
            EntityName = nameof(ActualRun),
            EntityKey = run.Id.ToString(),
            UserId = userId,
            AfterValuesJson = JsonSerializer.Serialize(new
            {
                run.Id,
                RevisionId = revision.Id,
                revision.RevisionNumber,
                revision.OperationType,
                run.Status,
                run.RunAt,
                Details = details
            }),
            SourceApplication = SourceApplication,
            CreatedAt = DateTimeOffset.UtcNow
        });
        return Task.CompletedTask;
    }

    private static T? ResolveTreatmentSelection<T>(
        IReadOnlyList<T> selections,
        long? treatmentSegmentId,
        string? treatmentSignature,
        Func<T, long?> segmentId,
        Func<T, string?> signature)
        where T : class
    {
        if (treatmentSegmentId is not null)
        {
            var exact = selections.Where(x => segmentId(x) == treatmentSegmentId
                && string.Equals(signature(x), treatmentSignature, StringComparison.Ordinal)).ToList();
            return exact.Count == 1 ? exact[0] : null;
        }

        if (string.IsNullOrWhiteSpace(treatmentSignature))
        {
            return selections.Count == 1 ? selections[0] : null;
        }

        var signatureMatches = selections
            .Where(x => string.Equals(signature(x), treatmentSignature, StringComparison.Ordinal))
            .ToList();
        var implicitMatches = signatureMatches.Where(x => segmentId(x) is null).ToList();
        if (implicitMatches.Count == 1)
        {
            return implicitMatches[0];
        }
        if (implicitMatches.Count > 1)
        {
            return null;
        }

        // Legacy forms did not post a segment id. Accept them only when the
        // signature still identifies one and only one current provenance row.
        return signatureMatches.Count == 1 ? signatureMatches[0] : null;
    }

    private static bool SameInventory(BinsRunEntry entry, InventorySnapshot snapshot) =>
        entry.WarehouseId == snapshot.WarehouseId
        && entry.RoomId == snapshot.RoomId
        && entry.CropYear == snapshot.CropYear
        && (entry.FruitProfileId is null || entry.FruitProfileId == snapshot.FruitProfileId)
        && string.Equals(entry.LotNumber, snapshot.Lot, StringComparison.OrdinalIgnoreCase)
        && string.Equals(entry.VarietyCode, snapshot.Variety, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "" : value.Trim();

    private InventorySnapshot ResolveActualRunGrowerNumber(
        InventorySnapshot snapshot,
        CanonicalGrowerResolutionSet growerResolver)
    {
        if (snapshot.CropYear < AuthoritativeStartCropYear || !string.IsNullOrWhiteSpace(snapshot.GrowerNumber))
        {
            return snapshot;
        }

        var matchingNumbers = growerResolver.MatchingGrowerNumbers(snapshot.Grower);
        return matchingNumbers.Count == 1
            ? snapshot with { GrowerNumber = matchingNumbers[0] }
            : snapshot;
    }

    private static string ActualRunLineLabel(InventorySnapshot snapshot) =>
        $"Source line {snapshot.Facility} / {snapshot.Room}, Grower Number {(string.IsNullOrWhiteSpace(snapshot.GrowerNumber) ? "unresolved" : snapshot.GrowerNumber)}, lot {snapshot.Lot}, variety {(string.IsNullOrWhiteSpace(snapshot.Variety) ? "unresolved" : snapshot.Variety)}";

    private static string LedgerInventoryKey(
        int warehouseId,
        int roomId,
        int? cropYear,
        string lot,
        string variety,
        int? fruitProfileId,
        int? growerLotId) =>
        $"L:{warehouseId}:{roomId}:{cropYear?.ToString() ?? "-"}:{Uri.EscapeDataString(lot.Trim())}:{Uri.EscapeDataString(variety.Trim())}:{fruitProfileId?.ToString() ?? "-"}:{growerLotId?.ToString() ?? "-"}";

    private static bool TryParseLedgerInventoryKey(
        string value,
        out int warehouseId,
        out int roomId,
        out int? cropYear,
        out string lot,
        out string variety,
        out int? fruitProfileId,
        out int? growerLotId,
        bool requireVariety = true)
    {
        warehouseId = 0;
        roomId = 0;
        cropYear = null;
        lot = "";
        variety = "";
        fruitProfileId = null;
        growerLotId = null;
        var parts = value.Split(':');
        if (parts.Length is not (6 or 7 or 8)
            || !parts[0].Equals("L", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(parts[1], out warehouseId)
            || !int.TryParse(parts[2], out roomId))
        {
            return false;
        }
        var parsedCropYear = 0;
        if (parts[3] != "-" && !int.TryParse(parts[3], out parsedCropYear))
        {
            return false;
        }
        if (parts[3] != "-")
        {
            cropYear = parsedCropYear;
        }
        lot = Uri.UnescapeDataString(parts[4]).Trim();
        variety = Uri.UnescapeDataString(parts[5]).Trim();
        if (parts.Length >= 7 && parts[6] != "-")
        {
            if (!int.TryParse(parts[6], out var parsedFruitProfileId))
            {
                return false;
            }
            fruitProfileId = parsedFruitProfileId;
        }
        if (parts.Length == 8 && parts[7] != "-")
        {
            if (!int.TryParse(parts[7], out var parsedGrowerLotId))
            {
                return false;
            }
            growerLotId = parsedGrowerLotId;
        }
        return warehouseId > 0 && roomId > 0 && lot.Length > 0 && (!requireVariety || variety.Length > 0);
    }

    private static RoomInventoryAdjustment CreateAdjustment(InventorySnapshot snapshot, int changeAmount, int previous, int next, string adjustmentType, int? userId, DateTimeOffset adjustmentAt, string? notes) =>
        new()
        {
            ReceiptId = null,
            CropYear = snapshot.CropYear,
            WarehouseId = snapshot.WarehouseId,
            RoomId = snapshot.RoomId,
            GrowerLotId = snapshot.GrowerLotId,
            FruitProfileId = snapshot.FruitProfileId,
            GrowerName = snapshot.Grower,
            LotNumber = snapshot.Lot,
            PoolStart = snapshot.PoolStart,
            VarietyCode = snapshot.Variety,
            OldBinCount = previous,
            ChangeAmount = changeAmount,
            NewBinCount = next,
            AdjustmentType = adjustmentType,
            Source = "Bins Run",
            InventoryStatus = string.IsNullOrWhiteSpace(snapshot.InventoryStatus) ? null : snapshot.InventoryStatus,
            Reason = adjustmentType,
            Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(),
            AdjustmentAt = adjustmentAt,
            CreatedByUserId = userId,
            CreatedAt = DateTimeOffset.UtcNow
        };

    private static RoomInventoryAdjustment CreateReversalAdjustment(
        InventorySnapshot snapshot,
        BinsRunEntry original,
        int previous,
        int next,
        int? userId,
        DateTimeOffset adjustmentAt,
        string? notes)
    {
        var adjustment = CreateAdjustment(
            snapshot,
            original.BinsRun,
            previous,
            next,
            ReversalAdjustmentType,
            userId,
            adjustmentAt,
            notes);

        // A reversal restores the persisted transaction identity. The current aggregate
        // snapshot can carry blank or later metadata and is not authoritative here.
        adjustment.InventoryStatus = NormalizeOptional(original.InventoryStatus);
        return adjustment;
    }

    private static BinsRunEntry CopyAsReversal(
        BinsRunEntry original,
        RoomInventoryAdjustment adjustment,
        int previous,
        int next,
        int? userId,
        string reason) =>
        new()
        {
            ReceiptId = original.ReceiptId,
            SourceInventoryAdjustmentId = original.SourceInventoryAdjustmentId,
            InventoryAdjustmentId = adjustment.Id,
            InventoryAdjustment = adjustment,
            WarehouseId = original.WarehouseId,
            RoomId = original.RoomId,
            CropYear = original.CropYear,
            GrowerLotId = original.GrowerLotId,
            FruitProfileId = original.FruitProfileId,
            GrowerName = original.GrowerName,
            LotNumber = original.LotNumber,
            PoolStart = original.PoolStart,
            VarietyCode = original.VarietyCode,
            InventoryStatus = original.InventoryStatus,
            PreviousAvailableBins = previous,
            BinsRun = original.BinsRun,
            NewAvailableBins = next,
            Notes = reason,
            RunAt = DateTimeOffset.UtcNow,
            CreatedByUserId = userId,
            CreatedAt = DateTimeOffset.UtcNow,
            ActualRunId = original.ActualRunId,
            ActualRunRevisionId = original.ActualRunRevisionId,
            TransactionType = ActualRunTransactionTypes.Reversal,
            ReversesBinsRunEntryId = original.Id,
            ReportingFacilityWarehouseId = original.ReportingFacilityWarehouseId,
            ReportingFacilityCodeSnapshot = original.ReportingFacilityCodeSnapshot,
            ReportingFacilityAssignmentSource = original.ReportingFacilityAssignmentSource,
            ReportingFacilityAssignedByUserId = original.ReportingFacilityAssignedByUserId,
            ReportingFacilityAssignedAt = original.ReportingFacilityAssignedAt,
            ProductionTypeSnapshot = original.ProductionTypeSnapshot,
            IsOrganicSnapshot = original.IsOrganicSnapshot,
            GrowerNumberSnapshot = original.GrowerNumberSnapshot,
            ReportingCropYearSnapshot = original.ReportingCropYearSnapshot,
            ReportingFruitProfileIdSnapshot = original.ReportingFruitProfileIdSnapshot,
            ReportingVarietyCodeSnapshot = original.ReportingVarietyCodeSnapshot
            ,
            TreatmentStateSnapshot = original.TreatmentStateSnapshot
            ,
            TreatmentSignatureSnapshot = original.TreatmentSignatureSnapshot
            ,
            TreatmentSummarySnapshot = original.TreatmentSummarySnapshot
        };

    private async Task<IDbContextTransaction?> BeginTransactionIfSupportedAsync(CancellationToken cancellationToken)
    {
        var provider = dbContext.Database.ProviderName ?? "";
        return provider.Contains("InMemory", StringComparison.OrdinalIgnoreCase)
            ? null
            : await dbContext.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
    }

    private async Task<RunFacilityResolution> ResolveRunFacilityAsync(
        int userId,
        int? requestedWarehouseId,
        ActualRun? existingRun,
        bool canAdminEitherFacility,
        DateTimeOffset runAt,
        bool isAuthoritative,
        CancellationToken cancellationToken)
    {
        var employment = await ResolveEmploymentAtAsync(userId, runAt, cancellationToken);
        if (!isAuthoritative)
        {
            return existingRun is null && employment == EmploymentFacilities.Unassigned
                ? RunFacilityResolution.Failed("An administrator must assign your Employment Facility before you can record an Actual Run.")
                : RunFacilityResolution.NotAuthoritative();
        }
        if (await AuthoritativeWarehouseConfigurationErrorAsync(cancellationToken) is string facilityConfigurationError)
        {
            return RunFacilityResolution.Failed(facilityConfigurationError);
        }

        if (existingRun is not null)
        {
            if (existingRun.RunFacilityWarehouseId is null)
            {
                return RunFacilityResolution.Failed("This historical Actual Run has no Run Facility and cannot be corrected until its attribution is reviewed.");
            }
            if (requestedWarehouseId is not null && requestedWarehouseId != existingRun.RunFacilityWarehouseId)
            {
                return RunFacilityResolution.Failed("A correction must retain the Actual Run's original Run Facility.");
            }

            var persistedCode = existingRun.RunFacilityCodeSnapshot;
            if (string.IsNullOrWhiteSpace(persistedCode))
            {
                persistedCode = await dbContext.Warehouses.AsNoTracking()
                    .Where(x => x.Id == existingRun.RunFacilityWarehouseId)
                    .Select(x => x.Code)
                    .SingleOrDefaultAsync(cancellationToken);
            }
            if (persistedCode is not (EmploymentFacilities.Wp or EmploymentFacilities.Ebs))
            {
                return RunFacilityResolution.Failed("The Actual Run's persisted facility is not WP or EBS and requires review.");
            }
            if (employment is EmploymentFacilities.Wp or EmploymentFacilities.Ebs
                && !string.Equals(employment, persistedCode, StringComparison.OrdinalIgnoreCase)
                && !canAdminEitherFacility)
            {
                return RunFacilityResolution.Failed($"Your {employment} employment assignment cannot correct a {persistedCode} Actual Run.");
            }
            if (employment == EmploymentFacilities.Unassigned && !canAdminEitherFacility)
            {
                return RunFacilityResolution.Failed("An administrator must assign an Employment Facility before you can correct an Actual Run.");
            }

            return new RunFacilityResolution(
                existingRun.RunFacilityWarehouseId,
                persistedCode,
                existingRun.RunFacilityAssignmentSource ?? RunFacilityAssignmentSources.HistoricalBackfill,
                null);
        }

        if (employment == EmploymentFacilities.Unassigned)
        {
            return RunFacilityResolution.Failed("An administrator must assign your Employment Facility before you can record an Actual Run.");
        }

        if (employment is EmploymentFacilities.Wp or EmploymentFacilities.Ebs)
        {
            var assignedCandidates = await dbContext.Warehouses.AsNoTracking()
                .Where(x => x.IsActive && x.Code == employment)
                .Take(2)
                .ToListAsync(cancellationToken);
            if (assignedCandidates.Count != 1)
            {
                return RunFacilityResolution.Failed($"Exactly one active {employment} warehouse is required before runs can be recorded.");
            }
            var assigned = assignedCandidates[0];
            if (requestedWarehouseId is not null && requestedWarehouseId != assigned.Id)
            {
                return RunFacilityResolution.Failed($"Your Employment Facility requires this run to be credited to {employment}.");
            }
            return new RunFacilityResolution(assigned.Id, assigned.Code, RunFacilityAssignmentSources.Employment, null);
        }

        if (requestedWarehouseId is null)
        {
            return RunFacilityResolution.Failed("Shared / Management users must explicitly select WP or EBS as the Run Facility.");
        }
        var selected = await dbContext.Warehouses.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == requestedWarehouseId && x.IsActive, cancellationToken);
        if (selected?.Code is not (EmploymentFacilities.Wp or EmploymentFacilities.Ebs))
        {
            return RunFacilityResolution.Failed("Run Facility must be an active WP or EBS facility.");
        }
        if (await dbContext.Warehouses.AsNoTracking().CountAsync(
                x => x.IsActive && x.Code == selected.Code,
                cancellationToken) != 1)
        {
            return RunFacilityResolution.Failed($"Exactly one active {selected.Code} warehouse is required before runs can be recorded.");
        }
        return new RunFacilityResolution(selected.Id, selected.Code, RunFacilityAssignmentSources.SharedSelection, null);
    }

    private async Task<RunFacilityResolution> ResolveApprovedOverrideFacilityAsync(
        ActualRunOverrideRequest request,
        ActualRun? existingRun,
        CancellationToken cancellationToken)
    {
        if (request.RunFacilityWarehouseId is null)
        {
            return RunFacilityResolution.Failed("The pending override has no persisted Run Facility and cannot be applied.");
        }
        if (existingRun?.RunFacilityWarehouseId is int existingFacilityId
            && existingFacilityId != request.RunFacilityWarehouseId)
        {
            return RunFacilityResolution.Failed("The pending correction would change the Actual Run's original Run Facility.");
        }
        var code = request.RunFacilityCodeSnapshot;
        if (string.IsNullOrWhiteSpace(code))
        {
            code = await dbContext.Warehouses.AsNoTracking()
                .Where(x => x.Id == request.RunFacilityWarehouseId)
                .Select(x => x.Code)
                .SingleOrDefaultAsync(cancellationToken);
        }
        if (code is not (EmploymentFacilities.Wp or EmploymentFacilities.Ebs))
        {
            return RunFacilityResolution.Failed("The pending override's Run Facility is not WP or EBS.");
        }
        return new RunFacilityResolution(
            request.RunFacilityWarehouseId,
            code,
            request.RunFacilityAssignmentSource ?? RunFacilityAssignmentSources.HistoricalBackfill,
            null);
    }

    private async Task<RunFacilityResolution> ResolveLegacyReportingFacilityAsync(
        int? userId,
        ClaimsPrincipal principal,
        BinsRunEntry? existing,
        DateTimeOffset runAt,
        bool isAuthoritative,
        CancellationToken cancellationToken)
    {
        if (userId is null)
        {
            return RunFacilityResolution.Failed("The current user account could not be resolved.");
        }
        var employment = await ResolveEmploymentAtAsync(userId.Value, runAt, cancellationToken);
        var canAdminEitherFacility = await userAccessService.HasAccessAsync(
            principal,
            ApplicationAreas.BinsRun,
            PageAccessLevel.Admin,
            cancellationToken);

        if (!isAuthoritative)
        {
            return existing is null && employment == EmploymentFacilities.Unassigned
                ? RunFacilityResolution.Failed("An administrator must assign your Employment Facility before you can record a Bins Run.")
                : RunFacilityResolution.NotAuthoritative();
        }
        if (await AuthoritativeWarehouseConfigurationErrorAsync(cancellationToken) is string facilityConfigurationError)
        {
            return RunFacilityResolution.Failed(facilityConfigurationError);
        }

        if (existing is not null)
        {
            if (existing.ReportingFacilityWarehouseId is null
                || existing.ReportingFacilityCodeSnapshot is not (EmploymentFacilities.Wp or EmploymentFacilities.Ebs))
            {
                return RunFacilityResolution.Failed("This historical Bins Run has no Run Facility and cannot be corrected until its attribution is reviewed.");
            }
            if (employment is EmploymentFacilities.Wp or EmploymentFacilities.Ebs
                && !string.Equals(employment, existing.ReportingFacilityCodeSnapshot, StringComparison.OrdinalIgnoreCase)
                && !canAdminEitherFacility)
            {
                return RunFacilityResolution.Failed($"Your {employment} employment assignment cannot correct a {existing.ReportingFacilityCodeSnapshot} Bins Run.");
            }
            if (employment == EmploymentFacilities.Unassigned && !canAdminEitherFacility)
            {
                return RunFacilityResolution.Failed("An administrator must assign your Employment Facility before you can correct a Bins Run.");
            }
            return new RunFacilityResolution(
                existing.ReportingFacilityWarehouseId,
                existing.ReportingFacilityCodeSnapshot,
                existing.ReportingFacilityAssignmentSource,
                null);
        }

        if (employment == EmploymentFacilities.Shared)
        {
            return RunFacilityResolution.Failed("Shared / Management employees must use Record Actual Run to select WP or EBS explicitly.");
        }
        if (employment is not (EmploymentFacilities.Wp or EmploymentFacilities.Ebs))
        {
            return RunFacilityResolution.Failed("An administrator must assign your Employment Facility before you can record a Bins Run.");
        }
        var facilityCandidates = await dbContext.Warehouses.AsNoTracking()
            .Where(x => x.IsActive && x.Code == employment)
            .Take(2)
            .ToListAsync(cancellationToken);
        return facilityCandidates.Count != 1
            ? RunFacilityResolution.Failed($"Exactly one active {employment} warehouse is required before runs can be recorded.")
            : new RunFacilityResolution(facilityCandidates[0].Id, facilityCandidates[0].Code, RunFacilityAssignmentSources.Employment, null);
    }

    private async Task<string> ResolveEmploymentAtAsync(
        int userId,
        DateTimeOffset runAt,
        CancellationToken cancellationToken)
    {
        var user = await dbContext.Users.AsNoTracking()
            .Where(x => x.Id == userId && x.IsActive)
            .Select(x => new { x.EmploymentFacility, x.EmploymentEffectiveAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null)
        {
            return EmploymentFacilities.Unassigned;
        }

        var history = await dbContext.UserEmploymentHistory.AsNoTracking()
            .Where(x => x.UserId == userId)
            .Select(x => new
            {
                x.Id,
                x.UserId,
                x.PreviousEmploymentFacility,
                x.EmploymentFacility,
                x.EffectiveAt
            })
            .ToListAsync(cancellationToken);
        var transitions = history
            .OrderBy(x => x.EffectiveAt)
            .ThenBy(x => x.Id)
            .Select(x => new RunReportingService.EmploymentTransition(
                x.UserId,
                x.PreviousEmploymentFacility,
                x.EmploymentFacility,
                x.EffectiveAt))
            .ToList();
        return RunReportingService.ResolveEmploymentAt(
            user.EmploymentFacility,
            user.EmploymentEffectiveAt,
            transitions,
            runAt);
    }

    private async Task<string?> AuthoritativeWarehouseConfigurationErrorAsync(CancellationToken cancellationToken)
    {
        var facilities = await dbContext.Warehouses.AsNoTracking()
            .Where(x => x.IsActive && (x.Code == EmploymentFacilities.Wp || x.Code == EmploymentFacilities.Ebs))
            .Select(x => x.Code)
            .ToListAsync(cancellationToken);
        return new[] { EmploymentFacilities.Wp, EmploymentFacilities.Ebs }
            .All(code => facilities.Count(x => string.Equals(x, code, StringComparison.OrdinalIgnoreCase)) == 1)
            ? null
            : "Exactly one active WP warehouse and one active EBS warehouse are required before authoritative runs can be recorded.";
    }

    private async Task<int?> CurrentUserIdAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var email = user.FindFirstValue(ClaimTypes.Email);
        return string.IsNullOrWhiteSpace(email)
            ? null
            : await dbContext.Users.AsNoTracking().Where(x => x.Email == email).Select(x => (int?)x.Id).SingleOrDefaultAsync(cancellationToken);
    }

    private sealed record RunFacilityResolution(int? WarehouseId, string? Code, string? AssignmentSource, string? Error)
    {
        public static RunFacilityResolution Failed(string error) => new(null, null, null, error);
        public static RunFacilityResolution NotAuthoritative() => new(null, null, null, null);
    }

    private async Task AddAuditAsync(string action, BinsRunEntry entry, int? userId, object? before, object? after, CancellationToken cancellationToken)
    {
        dbContext.AuditLogs.Add(new AuditLog
        {
            Action = action,
            EntityName = nameof(BinsRunEntry),
            EntityKey = entry.Id.ToString(),
            UserId = userId,
            BeforeValuesJson = before is null ? null : JsonSerializer.Serialize(before),
            AfterValuesJson = after is null ? null : JsonSerializer.Serialize(after),
            SourceApplication = SourceApplication,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await Task.CompletedTask;
    }

    private static object EntrySnapshot(BinsRunEntry entry) => new
    {
        entry.Id,
        entry.RoomId,
        entry.ReceiptId,
        entry.SourceInventoryAdjustmentId,
        entry.InventoryAdjustmentId,
        entry.GrowerName,
        entry.LotNumber,
        entry.VarietyCode,
        entry.PreviousAvailableBins,
        entry.BinsRun,
        entry.NewAvailableBins,
        entry.RunAt,
        entry.IsReversed,
        entry.ReverseReason
    };

    private static IReadOnlyDictionary<string, decimal> DeserializeDistribution(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, decimal>>(json)
                ?? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string CurrentStorageLotKey(int roomId, string lot, string variety) =>
        RoomInventoryImportService.CurrentStorageLotKey(roomId, lot, variety);

    private static CanonicalQcFruitIdentity? QcIdentity(InventorySnapshot snapshot) =>
        CanonicalQcFruitIdentity.Create(
            snapshot.CropYear,
            snapshot.GrowerLotId,
            snapshot.GrowerNumber ?? snapshot.Lot,
            snapshot.Lot,
            snapshot.FruitProfileId,
            snapshot.Variety,
            snapshot.ProductionType,
            snapshot.IsOrganic);

    private static string QcIdentityKey(InventorySnapshot snapshot) =>
        QcIdentity(snapshot)?.LookupKey ?? $"UNRESOLVED:{snapshot.InventoryKey}";

    private static string ReceiptLotNumber(Receipt receipt) =>
        !string.IsNullOrWhiteSpace(receipt.GrowerNumber) ? receipt.GrowerNumber! : receipt.LotCode;

    private static IReadOnlyList<long> TreatmentApplicationIds(string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) return [];
        var marker = signature.IndexOf("|a:", StringComparison.Ordinal);
        if (marker < 0) return [];
        return signature[(marker + 3)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => long.TryParse(value, out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()
            .ToList();
    }

    private static RoomInventoryLedgerSnapshot ToLedgerSnapshot(InventorySnapshot x) => new(
        x.WarehouseId,
        x.Facility,
        x.RoomId,
        x.Room,
        "",
        x.CropYear,
        x.GrowerLotId,
        x.FruitProfileId,
        x.Grower,
        x.GrowerNumber,
        x.Lot,
        x.PoolStart,
        x.Variety,
        x.Variety,
        x.Variety,
        x.FruitType,
        x.ProductionType,
        x.IsOrganic,
        x.InventoryStatus,
        0, 0, 0, 0, 0, 0, 0, 0, 0,
        x.CurrentBins,
        0,
        x.ReceiptDate ?? DateTimeOffset.MinValue,
        x.ReceiptDate ?? DateTimeOffset.MinValue,
        x.InventoryAdjustmentId ?? 0,
        x.ReceiptReference ?? "");

    private static RunProjectionInventorySource ToPlanningInventory(InventorySnapshot x) =>
        new(
            x.InventoryKey,
            x.ReceiptId,
            x.ReceiptReference,
            x.InventoryAdjustmentId,
            x.WarehouseId,
            x.RoomId,
            x.Facility,
            x.Room,
            x.FruitProfileId,
            x.FruitType,
            x.CanonicalOrchardBlockId,
            x.Grower,
            x.GrowerNumber,
            x.Lot,
            x.Variety,
            x.CurrentBins,
            x.ReceiptDate);

    private sealed record InventorySnapshot(
        string InventoryKey,
        long? ReceiptId,
        string? ReceiptReference,
        long? InventoryAdjustmentId,
        int WarehouseId,
        int RoomId,
        string Facility,
        string Room,
        int? CropYear,
        int? GrowerLotId,
        int? FruitProfileId,
        string Grower,
        string? GrowerNumber,
        string Lot,
        string? PoolStart,
        string Variety,
        string FruitType,
        string ProductionType,
        bool? IsOrganic,
        int? CanonicalOrchardBlockId,
        string InventoryStatus,
        int CurrentBins,
        DateTimeOffset? ReceiptDate);

    private sealed record LotSampleDistribution(
        SizeSampleDistribution SizeDistribution,
        IReadOnlyDictionary<string, decimal> GradePercentages,
        DateTimeOffset SampleTakenAt);
}
