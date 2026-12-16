namespace CropQc.Web.Models;

public enum RoomExportScope { All, Filtered, Room }

public sealed record RoomExportLot(RoomLotSummaryViewModel Lot, decimal? ReceivingPressureLbs)
{
    public string EvidenceIdentity { get; init; } = "";
    public RoomExportPressure Pressure { get; init; } = new();
    public IReadOnlyList<RoomExportInspection> Inspections { get; init; } = [];
}

public sealed record RoomExportPressure(
    decimal? Receiving = null, decimal? Current = null, decimal? Change30 = null,
    decimal? Change60 = null, decimal? Change90 = null, decimal? SinceReceiving = null);

// Sample IDs are retained only in the snapshot to deduplicate shared evidence, never displayed.
public sealed record RoomExportInspection(long SampleId, int Inspected, bool Incomplete,
    bool MissingDefectDenominator, IReadOnlyList<RoomExportDefect> Defects);
public sealed record RoomExportDefect(int ClassificationId, string Name, int Count);

public sealed record RoomDashboardExportSnapshot(
    DateTimeOffset AsOfUtc,
    RoomExportScope Scope,
    RoomSummaryFilterForm Filter,
    IReadOnlyList<RoomSummaryItemViewModel> Rooms,
    IReadOnlyList<RoomExportLot> Lots);
