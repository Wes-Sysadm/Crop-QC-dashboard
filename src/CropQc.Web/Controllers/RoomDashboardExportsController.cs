using System.Diagnostics;
using CropQc.Web.Models;
using CropQc.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CropQc.Web.Controllers;

[Authorize(Policy = AccessPolicyNames.RoomsView)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class RoomDashboardExportsController(
    IDashboardDataService dataService, ILogger<RoomDashboardExportsController> logger) : Controller
{
    [HttpGet("/Dashboard/Rooms/Export/All")]
    [Authorize(Policy = AccessPolicyNames.DashboardView)]
    public Task<IActionResult> All(CancellationToken cancellationToken) => Export(RoomExportScope.All, null, null, cancellationToken);

    [HttpGet("/Dashboard/Rooms/Export/Filtered")]
    [Authorize(Policy = AccessPolicyNames.DashboardView)]
    public Task<IActionResult> Filtered([FromQuery] RoomSummaryFilterForm filter, CancellationToken cancellationToken) =>
        Export(RoomExportScope.Filtered, filter, null, cancellationToken);

    [HttpGet("/Dashboard/Rooms/{roomId:int}/Export")]
    public Task<IActionResult> Room(int roomId, CancellationToken cancellationToken) => Export(RoomExportScope.Room, null, roomId, cancellationToken);

    private async Task<IActionResult> Export(RoomExportScope scope, RoomSummaryFilterForm? filter, int? roomId, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            var snapshot = await dataService.GetRoomDashboardExportAsync(scope, filter, roomId, ct);
            if (snapshot is null) return NotFound();
            ct.ThrowIfCancellationRequested();
            var bytes = RoomDashboardWorkbook.Build(snapshot);
            logger.LogInformation("Room Excel export {Scope}: {RoomCount} rooms, {LotCount} lots, {Bytes} bytes in {ElapsedMs} ms",
                scope, snapshot.Rooms.Count, snapshot.Lots.Count, bytes.Length, timer.ElapsedMilliseconds);
            return File(bytes, RoomDashboardWorkbook.ContentType, RoomDashboardWorkbook.FileName(snapshot));
        }
        catch (InvalidOperationException ex)
        {
            logger.LogError(ex, "Room Excel export failed for {Scope}", scope);
            return Problem("The room export could not be completed. Refresh the dashboard and try again; contact an administrator if this continues.", statusCode: 503);
        }
    }
}
