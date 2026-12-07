using System.Reflection;
using System.Security.Claims;
using Imp.Api.Controllers;
using Imp.Api.Data;
using Imp.Api.Errors;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Imp.Api.Tests;

// POST /api/deleted-boxes/{id}/restore (docs/api/deleted-items.md). Boxes come from BoxTestData and are soft-deleted
// with SoftDeleteAsync, which writes no audit entry, so the only audit rows for the test employee are the ones a
// restore writes. Master mode itself is checked by the attribute on the class (DeletedBoxesControllerTests).
public class DeletedBoxesRestoreTests {
    private const string NoSuchBox = "This box doesn't exist.";
    private const string NotDeleted = "This box isn't in Deleted Items.";

    // Setup

    private static DeletedBoxesController ControllerFor(int employeeId, int deviceId) {
        var identity = new ClaimsIdentity(new[] {
            new Claim(TokenClaims.Kind, TokenClaims.SessionKind),
            new Claim(TokenClaims.EmployeeId, employeeId.ToString()),
            new Claim(TokenClaims.DeviceId, deviceId.ToString()),
        }, "test");
        return new DeletedBoxesController(new MySqlConnectionFactory(TestDatabase.ConnectionString)) {
            ControllerContext = new ControllerContext {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
            }
        };
    }

    private static DeletedBoxesController ControllerFor(TestDatabase db) => ControllerFor(db.EmployeeId, db.DeviceId);

    private static async Task<Box> RestoreAsync(TestDatabase db, int id) =>
        Assert.IsType<Box>(Assert.IsType<OkObjectResult>(
            await ControllerFor(db).Restore(id, CancellationToken.None)).Value);

    private static Task<ApiError> RefusedAsync(TestDatabase db, int id) =>
        Assert.ThrowsAsync<ApiError>(() => ControllerFor(db).Restore(id, CancellationToken.None));

    // A soft-deleted box, deleted by another employee, so the tests can tell the deleter from the restorer.
    private static async Task<int> DeletedBoxAsync(TestDatabase db, BoxTestData data, bool isRacked = true,
            DateTime? rackedSince = null) {
        var id = await data.LoneBoxAsync(rackedSince, isRacked);
        await data.SoftDeleteAsync(id, await db.CreateEmployeeAsync());
        return id;
    }

    // raw columns a restore changes
    private sealed class RestoreColumns {
        public DateTime? DeletedAt { get; set; }
        public int? DeletedBy { get; set; }
        public DateTime? LastUpdatedAt { get; set; }
        public int? LastUpdatedBy { get; set; }
    }

    private static async Task<RestoreColumns> ColumnsAsync(TestDatabase db, int id) {
        var rows = await Dapper.SqlMapper.QueryAsync<RestoreColumns>(db.Connection,
            "SELECT deleted_at, deleted_by, last_updated_at, last_updated_by FROM BOX WHERE id = @id", new { id });
        return Assert.Single(rows);
    }

    // Routing

    [Fact]
    public void Restore_IsAPostToABoxNumber() {
        var post = typeof(DeletedBoxesController).GetMethod(nameof(DeletedBoxesController.Restore))!
            .GetCustomAttribute<HttpPostAttribute>();

        Assert.Equal("{id:int}/restore", post!.Template);
    }

    // 200

    [DatabaseFact]
    public async Task Restore_Returns200_WithTheBoxNoLongerDeleted() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        await data.AlertThresholdDaysAsync();
        var id = await DeletedBoxAsync(db, data);

        var box = await RestoreAsync(db, id);

        Assert.Equal(id, box.Id);
        Assert.Null(box.DeletedAt);
        Assert.Null(box.DeletedBy);
        Assert.Equal(db.EmployeeId, box.LastUpdatedBy!.Id);
    }

    [DatabaseFact]
    public async Task Restore_ClearsTheDeleteColumns_AndMovesLastUpdatedForward() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        await data.AlertThresholdDaysAsync();
        var id = await DeletedBoxAsync(db, data);
        var before = await ColumnsAsync(db, id);

        await RestoreAsync(db, id);

        var after = await ColumnsAsync(db, id);
        Assert.Null(after.DeletedAt);
        Assert.Null(after.DeletedBy);
        Assert.Equal(db.EmployeeId, after.LastUpdatedBy);
        // the soft delete and the restore land in the same second here, so this shows the one-second step
        Assert.True(after.LastUpdatedAt >= before.LastUpdatedAt!.Value.AddSeconds(1));
    }

    [DatabaseFact]
    public async Task Restore_KeepsRackStatusAndRackedSince() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        await data.AlertThresholdDaysAsync();
        var since = BoxTestData.Today.AddDays(-400);
        var racked = await DeletedBoxAsync(db, data, isRacked: true, rackedSince: since);
        var unracked = await DeletedBoxAsync(db, data, isRacked: false, rackedSince: since);

        var r = await RestoreAsync(db, racked);
        var u = await RestoreAsync(db, unracked);

        Assert.True(r.IsRacked);
        Assert.Equal(DateOnly.FromDateTime(since), r.RackedSince);
        Assert.Equal(400, r.DaysStored);
        Assert.True(r.StoredTooLong);   // it may come back already stored too long
        Assert.False(u.IsRacked);
        Assert.Equal(DateOnly.FromDateTime(since), u.RackedSince);
    }

    [DatabaseFact]
    public async Task Restore_TheBoxShowsInSearch_AndLeavesDeletedItems() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        await data.AlertThresholdDaysAsync();
        var categoryId = await data.CategoryAsync();
        var id = await data.BoxAsync(categoryId, await data.BuildingAsync());
        await data.SoftDeleteAsync(id, db.EmployeeId);

        await RestoreAsync(db, id);

        var search = Assert.IsType<OkObjectResult>(await new BoxController(db.NewFactory())
            .GetBoxes(null, categoryId.ToString(), null, null, CancellationToken.None));
        var found = (IEnumerable<Box>)search.Value!.GetType().GetProperty("boxes")!.GetValue(search.Value)!;
        Assert.Equal(new[] { id }, found.Select(b => b.Id));
        var list = Assert.IsType<OkObjectResult>(await ControllerFor(db).GetAll(CancellationToken.None));
        var deleted = (IEnumerable<Box>)list.Value!.GetType().GetProperty("boxes")!.GetValue(list.Value)!;
        Assert.DoesNotContain(id, deleted.Select(b => b.Id));
    }

    // Audit

    [DatabaseFact]
    public async Task Restore_WritesOneElevatedBoxRestoredEntry() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        await data.AlertThresholdDaysAsync();
        var id = await DeletedBoxAsync(db, data);

        await RestoreAsync(db, id);

        var entry = Assert.Single(await db.RowsAsync());
        Assert.Equal("RESTORED", entry.ActionType);
        Assert.Equal("BOX", entry.TargetType);
        Assert.Equal(id, entry.TargetId);
        Assert.Equal($"#{id}", entry.TargetLabel);
        Assert.Equal(db.DeviceId, entry.DeviceId);
        Assert.True(entry.IsElevated);
        Assert.Null(entry.Details);
    }

    [DatabaseFact]
    public async Task Restore_WhenTheAuditEntryFails_TheBoxStaysDeleted() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var id = await DeletedBoxAsync(db, data);
        var before = await ColumnsAsync(db, id);
        var missingDevice = await db.ScalarAsync<int>("SELECT COALESCE(MAX(id), 0) + 100000 FROM DEVICE");

        var error = await Assert.ThrowsAsync<MySqlConnector.MySqlException>(
            () => ControllerFor(db.EmployeeId, missingDevice).Restore(id, CancellationToken.None));

        // fails on the audit insert, after the UPDATE ran
        Assert.Contains("AUDIT_LOG", error.Message);
        var after = await ColumnsAsync(db, id);
        Assert.Equal(before.DeletedAt, after.DeletedAt);
        Assert.Equal(before.DeletedBy, after.DeletedBy);
        Assert.Equal(before.LastUpdatedAt, after.LastUpdatedAt);
    }

    // 404

    [DatabaseFact]
    public async Task MissingBox_Is404() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);

        var error = await RefusedAsync(db, await data.MissingBoxIdAsync());

        Assert.Equal(404, error.StatusCode);
        Assert.Equal(NoSuchBox, error.Message);
        Assert.Empty(await db.RowsAsync());
    }

    [DatabaseFact]
    public async Task BoxThatIsNotDeleted_Is404_AndIsUnchanged() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var id = await data.LoneBoxAsync();
        var before = await ColumnsAsync(db, id);

        var error = await RefusedAsync(db, id);

        Assert.Equal(404, error.StatusCode);
        Assert.Equal(NotDeleted, error.Message);
        Assert.Equal(before.LastUpdatedAt, (await ColumnsAsync(db, id)).LastUpdatedAt);
        Assert.Empty(await db.RowsAsync());
    }

    [DatabaseFact]
    public async Task SimultaneousRestores_OneWins_OneGets404() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        await data.AlertThresholdDaysAsync();
        var id = await DeletedBoxAsync(db, data);

        async Task<int> StatusOf() {
            try { await ControllerFor(db).Restore(id, CancellationToken.None); return 200; }
            catch (ApiError e) { return e.StatusCode; }
        }
        var statuses = await Task.WhenAll(StatusOf(), StatusOf());

        Assert.Equal(new[] { 200, 404 }, statuses.OrderBy(x => x));
        Assert.Single(await db.RowsAsync());
    }
}
