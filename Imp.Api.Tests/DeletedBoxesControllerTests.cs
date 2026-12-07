using System.Reflection;
using Imp.Api.Controllers;
using Imp.Api.Data;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Imp.Api.Tests;

// Tests for GET /api/deleted-boxes (docs/api/deleted-items.md). They call the controller directly, against the
// Docker database, with boxes each test makes and soft-deletes for itself (see BoxTestData). The sample data's
// deleted boxes are in the list too, so each test checks only its own boxes and what is true of every box.
public class DeletedBoxesControllerTests {
    private static DeletedBoxesController Controller() => new(new MySqlConnectionFactory(TestDatabase.ConnectionString));

    private static async Task<List<Box>> ListAsync() {
        var result = Assert.IsType<OkObjectResult>(await Controller().GetAll(CancellationToken.None));
        var boxes = result.Value!.GetType().GetProperty("boxes")!.GetValue(result.Value);
        return Assert.IsAssignableFrom<IEnumerable<Box>>(boxes).ToList();
    }

    // Who can call it (the 403 itself is tested in RequireMasterModeAttributeTests)

    [Fact]
    public void Controller_NeedsTheSessionToken() {
        var authorize = typeof(DeletedBoxesController).GetCustomAttribute<AuthorizeAttribute>();

        Assert.NotNull(authorize);
        Assert.Equal(AuthPolicies.Session, authorize!.Policy);
    }

    [Fact]
    public void Controller_NeedsMasterMode() {
        Assert.NotNull(typeof(DeletedBoxesController).GetCustomAttribute<RequireMasterModeAttribute>());
    }

    // GET /api/deleted-boxes

    [DatabaseFact]
    public async Task GetAll_ListsOnlySoftDeletedBoxes() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        await data.AlertThresholdDaysAsync();
        var deleted = await data.LoneBoxAsync();
        var active = await data.LoneBoxAsync();
        await data.SoftDeleteAsync(deleted, db.EmployeeId);

        var boxes = await ListAsync();

        Assert.Contains(deleted, boxes.Select(b => b.Id));
        Assert.DoesNotContain(active, boxes.Select(b => b.Id));
        Assert.All(boxes, b => Assert.NotNull(b.DeletedAt));
    }

    [DatabaseFact]
    public async Task GetAll_FillsInWhoDeletedItAndTheBoxShape() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        await data.AlertThresholdDaysAsync();
        var categoryName = BoxTestData.RandomName("test-category-");
        var category = await data.CategoryAsync(categoryName);
        var building = await data.BuildingAsync();
        var id = await data.BoxAsync(category, building, BoxTestData.Today.AddDays(-30), shelfLetter: "C", shelfLevel: 2);
        await data.SoftDeleteAsync(id, db.EmployeeId);

        var box = (await ListAsync()).Single(b => b.Id == id);

        Assert.Equal(db.EmployeeId, box.DeletedBy!.Id);
        Assert.Equal(categoryName, box.Category.Name);
        Assert.Equal("C", box.ShelfLetter);
        Assert.Equal(2, box.ShelfLevel);
        Assert.Equal(30, box.DaysStored);
    }

    [DatabaseFact]
    public async Task GetAll_MostRecentlyDeletedFirst_ThenBoxNumber() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        await data.AlertThresholdDaysAsync();
        // Box numbers count up, so newerLow < newerHigh, and older has the lowest number of all: if the list were
        // sorted by number alone, older would come first.
        var older = await data.LoneBoxAsync();
        var newerLow = await data.LoneBoxAsync();
        var newerHigh = await data.LoneBoxAsync();
        // Fixed times far in the future, so these three come before every other deleted box in the list.
        var later = new DateTime(2099, 1, 2, 12, 0, 0);
        var earlier = new DateTime(2099, 1, 1, 12, 0, 0);
        await db.ExecuteAsync("UPDATE BOX SET deleted_at = @at, deleted_by = @by WHERE id = @id",
            new { at = earlier, by = db.EmployeeId, id = older });
        await db.ExecuteAsync("UPDATE BOX SET deleted_at = @at, deleted_by = @by WHERE id IN @ids",
            new { at = later, by = db.EmployeeId, ids = new[] { newerHigh, newerLow } });

        var ids = (await ListAsync()).Select(b => b.Id).Take(3).ToList();

        Assert.Equal(new[] { newerLow, newerHigh, older }, ids);
    }
}
