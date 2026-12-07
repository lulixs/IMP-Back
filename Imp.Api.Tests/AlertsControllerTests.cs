using System.Reflection;
using Imp.Api.Controllers;
using Imp.Api.Data;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Imp.Api.Tests;

// Tests for GET /api/alerts (docs/api/alerts.md). They call the controller directly, against the Docker database,
// with boxes each test makes for itself (see BoxTestData). The sample data's boxes are in the database too, so the
// tests check their own boxes, plus what is true of every box in the reply.
public class AlertsControllerTests {
    private static async Task<AlertList> AlertsAsync() {
        var controller = new AlertsController(new MySqlConnectionFactory(TestDatabase.ConnectionString));
        var result = Assert.IsType<OkObjectResult>((await controller.Get(CancellationToken.None)).Result);
        return Assert.IsType<AlertList>(result.Value);
    }

    private static List<int> Ids(AlertList alerts) => alerts.Boxes.Select(b => b.Id).ToList();

    [Fact]
    public void Controller_NeedsTheSessionToken() {
        var authorize = typeof(AlertsController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.Equal(AuthPolicies.Session, authorize?.Policy);
    }

    [DatabaseFact]
    public async Task Alerts_HasTheThresholdFromTheMasterAccount() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);

        var alerts = await AlertsAsync();

        Assert.Equal(await data.AlertThresholdDaysAsync(), alerts.AlertThresholdDays);
    }

    [DatabaseFact]
    public async Task Alerts_ListsARackedBoxFromTheThresholdOn_AndNotTheDayBefore() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var threshold = await data.AlertThresholdDaysAsync();
        var onTheDay = await data.LoneBoxAsync(BoxTestData.Today.AddDays(-threshold));
        var dayBefore = await data.LoneBoxAsync(BoxTestData.Today.AddDays(-(threshold - 1)));

        var ids = Ids(await AlertsAsync());

        Assert.Contains(onTheDay, ids);
        Assert.DoesNotContain(dayBefore, ids);
    }

    [DatabaseFact]
    public async Task Alerts_LeavesOutUnrackedAndSoftDeletedBoxes() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var old = BoxTestData.Today.AddDays(-(await data.AlertThresholdDaysAsync() + 30));
        var unracked = await data.LoneBoxAsync(old, isRacked: false);
        var deleted = await data.LoneBoxAsync(old);
        await data.SoftDeleteAsync(deleted, db.EmployeeId);

        var ids = Ids(await AlertsAsync());

        Assert.DoesNotContain(unracked, ids);
        Assert.DoesNotContain(deleted, ids);
    }

    [DatabaseFact]
    public async Task Alerts_AreOldestFirst_WithTheBoxNumberBreakingTies() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var threshold = await data.AlertThresholdDaysAsync();
        // Made newest first, so the box numbers alone would give the wrong order.
        var newer = await data.LoneBoxAsync(BoxTestData.Today.AddDays(-(threshold + 10)));
        var tieB = await data.LoneBoxAsync(BoxTestData.Today.AddDays(-(threshold + 3000)));
        var tieA = await data.LoneBoxAsync(BoxTestData.Today.AddDays(-(threshold + 3000)));

        var alerts = await AlertsAsync();
        var mine = Ids(alerts).Where(id => id == newer || id == tieA || id == tieB).ToList();

        Assert.Equal(new[] { Math.Min(tieA, tieB), Math.Max(tieA, tieB), newer }, mine);
        // And the whole list is in that order, sample data included.
        var order = alerts.Boxes.Select(b => (b.RackedSince, b.Id)).ToList();
        Assert.Equal(order.OrderBy(o => o.RackedSince).ThenBy(o => o.Id), order);
    }

    [DatabaseFact]
    public async Task Alerts_EveryBoxIsInTheFullShape_AndStoredTooLong() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var threshold = await data.AlertThresholdDaysAsync();
        var mine = await data.LoneBoxAsync(BoxTestData.Today.AddDays(-(threshold + 5)));

        var alerts = await AlertsAsync();

        Assert.All(alerts.Boxes, box => {
            Assert.True(box.StoredTooLong);
            Assert.True(box.IsRacked);
            Assert.Null(box.DeletedAt);
            Assert.True(box.DaysStored >= threshold);
        });
        var box = alerts.Boxes.Single(b => b.Id == mine);
        Assert.Equal(threshold + 5, box.DaysStored);
        Assert.False(string.IsNullOrEmpty(box.Category.Name));
        Assert.False(string.IsNullOrEmpty(box.Building.Name));
    }
}
