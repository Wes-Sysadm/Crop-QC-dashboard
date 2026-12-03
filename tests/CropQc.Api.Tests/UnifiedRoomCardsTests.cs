using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using CropQc.Data.Entities;
using CropQc.Web.Models;
using CropQc.Web.Services;
using Microsoft.EntityFrameworkCore;
using static CropQc.Api.Tests.RoomQualityProfileTests;

namespace CropQc.Api.Tests;

public sealed class UnifiedRoomCardsTests
{
    [InventoryPostgresFact]
    public async Task Listings_share_defaults_filters_complete_profiles_and_attention_order_without_writes()
    {
        await using var f = await Seed();
        await using var db = f.CreateDbContext();
        var before = await f.Snapshot();
        var service = Dashboard(db);
        foreach (var filter in new RoomSummaryFilterForm?[] { null, new(), new() { Facility = "WP", Variety = "GALA" },
            new() { RoomStatus = "All" }, new() { RoomStatus = "Empty" },
            new() { Facility = "EBS", EbsLocation = "Lamb", Variety = "GALA" }, new() { Facility = "WP", Variety = "ABSENT" } })
        {
            var home = await service.GetHomeDashboardAsync(filter, default);
            var rooms = await service.GetRoomsAsync(filter, default);
            Assert.Null(home.DataWarning); Assert.Null(rooms.DataWarning);
            Assert.Equal(JsonSerializer.Serialize(home.RoomSummaries), JsonSerializer.Serialize(rooms.Rooms));
            Assert.Equal(home.VarietyOptions, rooms.VarietyOptions);
            Assert.Equal(home.RoomSummaryFilter.RoomStatus, rooms.Filter.RoomStatus);
            Assert.Equal(home.CanApplyTreatment, rooms.CanApplyTreatment);
            Assert.Equal(home.CanManageRoomSeals, rooms.CanManageRoomSeals);
            if (filter is null)
            {
                Assert.Equal("WithFruit", rooms.Filter.RoomStatus);
                Assert.Equal(57, Assert.Single(rooms.Rooms).CurrentBinsCount);
            }
            if (filter?.Variety == "ABSENT")
            {
                Assert.Empty(rooms.Rooms);
                Assert.Contains(rooms.VarietyOptions, x => x.Key == "ABSENT");
            }
        }
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task Rendered_listings_share_cards_exports_actions_and_round_trip_filters()
    {
        await using var f = await Seed();
        await using (var db = f.CreateDbContext())
        {
            var role = await db.UserRoles.Where(x => x.UserId == 8000).Select(x => x.Role).SingleAsync();
            role.PageAccesses.Add(new() { AreaKey = ApplicationAreas.Dashboard, AccessLevel = "View" });
            role.PageAccesses.Add(new() { AreaKey = ApplicationAreas.Rooms, AccessLevel = "View" });
            role.PageAccesses.Add(new() { AreaKey = ApplicationAreas.RoomTransactions, AccessLevel = "Create" });
            var scheduled = await db.Rooms.SingleAsync(x => x.Id == 9002);
            scheduled.IsSealed = true; scheduled.SealedAt = DateTimeOffset.UtcNow.AddDays(1);
            await db.SaveChangesAsync();
        }
        await using var host = new RoomDashboardExportTests.ExportHost(f.Connection);
        using var client = host.Client("canonical-test@example.invalid", BuiltInRoleNames.Manager);
        var before = await f.Snapshot();
        const string query = "?Facility=WP&EbsLocation=All%20EBS&Variety=GALA&RoomStatus=WithFruit";
        var home = WebUtility.HtmlDecode(await client.GetStringAsync("/" + query));
        var rooms = WebUtility.HtmlDecode(await client.GetStringAsync("/Rooms" + query));
        string Card(string html) => Regex.Match(html, "<article data-room-id=.*?</article>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(Card(home));
        Assert.Equal(Card(home).Replace("RoomListing=Index", "RoomListing=Rooms"), Card(rooms));
        foreach (var html in new[] { home, rooms })
        {
            foreach (var text in new[] { "Export All Rooms", "Export Filtered Rooms", "Export This Room", "Count Breakdown", "Apply Treatment", "Edit Scheduled Seal", "Cancel Scheduled Seal", "data-expansion-key=\"room-9002-quality\"" })
                Assert.Contains(text, html);
            Assert.Contains("/Rooms/9002/Treatments/Apply", html);
            Assert.Contains("/Rooms/9002/Seal#cancel-scheduled-seal", html);
            Assert.Contains("Variety=GALA", html);
            Assert.Contains("value=\"WithFruit\" selected", html);
        }
        var roomLink = Regex.Match(rooms, "href=\"([^\"]*roomListing=Rooms[^\"]*)\"", RegexOptions.IgnoreCase).Groups[1].Value;
        Assert.NotEmpty(roomLink);
        var detail = WebUtility.HtmlDecode(await client.GetStringAsync(roomLink));
        Assert.Contains("Back to filtered room summary", detail);
        Assert.Contains("/Rooms?Facility=WP&EbsLocation=All%20EBS&RoomStatus=WithFruit&Variety=GALA", detail);
        Assert.Contains("data-expansion-key=\"room-9002-grower-", detail);
        Assert.Equal(before, await f.Snapshot());
    }

    [InventoryPostgresFact]
    public async Task View_only_cards_hide_operational_actions_and_existing_endpoints_reject_requests()
    {
        await using var f = await Seed();
        await using (var db = f.CreateDbContext())
        {
            var role = await db.UserRoles.Where(x => x.UserId == 8000).Select(x => x.Role).SingleAsync();
            role.PageAccesses.Add(new() { AreaKey = ApplicationAreas.Dashboard, AccessLevel = "View" });
            role.PageAccesses.Add(new() { AreaKey = ApplicationAreas.Rooms, AccessLevel = "View" });
            await db.SaveChangesAsync();
        }
        await using var host = new RoomDashboardExportTests.ExportHost(f.Connection);
        using var client = host.Client("canonical-test@example.invalid");
        var before = await f.Snapshot();
        foreach (var url in new[] { "/?Facility=WP", "/Rooms?Facility=WP" })
        {
            var html = await client.GetStringAsync(url);
            Assert.DoesNotContain(">Apply Treatment</a>", html);
            Assert.DoesNotContain(">Seal Room</a>", html);
            Assert.Contains("Count Breakdown", html);
            Assert.Contains("Export This Room", html);
        }
        foreach (var url in new[] { "/Rooms/9002/Seal", "/Rooms/9002/Treatments/Apply" })
        {
            var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Contains("AccessDenied", response.Headers.Location!.ToString());
        }
        Assert.Equal(before, await f.Snapshot());
    }
}
