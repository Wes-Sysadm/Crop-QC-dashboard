namespace CropQc.Web.Models;

public enum RoomExportScope { All, Filtered, Room }

public sealed record RoomExportLot(RoomLotSummaryViewModel Lot, decimal? ReceivingPressureLbs);

public sealed record RoomDashboardExportSnapshot(
    DateTimeOffset AsOfUtc,
    RoomExportScope Scope,
    RoomSummaryFilterForm Filter,
    IReadOnlyList<RoomSummaryItemViewModel> Rooms,
    IReadOnlyList<RoomExportLot> Lots);
