using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Dapper;
using Imp.Api.Controllers;
using Imp.Api.Data;
using Imp.Api.Errors;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Imp.Api.Tests;

// POST /api/buildings and DELETE /api/buildings/{id} (docs/api/buildings.md). They call the controller directly,
// against the Docker database, as this test's own employee and tablet. Buildings and boxes made for a test come
// from BoxTestData, and buildings made by POST are removed by DisposeAsync below, so no test leaves rows behind.
public class BuildingsWritesTests : IAsyncLifetime {
    private const string BlankName = "Enter a building name.";
    private const string LongName = "Building names can be at most 100 characters.";
    private const string NameTaken = "A building with this name already exists. Choose another name.";
    private const string NoSuchBuilding = "This building doesn't exist.";
    private const string InUse =
        "Boxes still use this building. Move the active boxes to another building. Restore and move the deleted boxes, or delete them permanently.";

    // Setup

    // xUnit makes a new instance of this class for every test, so this list only holds the current test's buildings.
    private readonly List<int> _addedIds = new();

    public Task InitializeAsync() => Task.CompletedTask;

    // Removes the buildings this test added through POST. Best effort, like BoxTestData: names are random.
    public async Task DisposeAsync() {
        if (_addedIds.Count == 0 || !TestDatabase.IsAvailable) return;
        try {
            await using var cleanup = await new MySqlConnectionFactory(TestDatabase.ConnectionString).OpenConnectionAsync();
            await cleanup.ExecuteAsync("DELETE FROM BUILDING WHERE id IN @ids", new { ids = _addedIds.ToArray() });
        } catch {
            // A leftover never collides with anything, since every test name is random.
        }
    }

    // A controller that acts as this test's employee on this test's tablet, like a real request with a session token.
    private static BuildingsController ControllerFor(TestDatabase db) {
        var identity = new ClaimsIdentity(new[] {
            new Claim(TokenClaims.Kind, TokenClaims.SessionKind),
            new Claim(TokenClaims.EmployeeId, db.EmployeeId.ToString()),
            new Claim(TokenClaims.DeviceId, db.DeviceId.ToString()),
        }, "test");

        return new BuildingsController(new MySqlConnectionFactory(TestDatabase.ConnectionString)) {
            ControllerContext = new ControllerContext {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
            }
        };
    }

    // Calls POST and checks it answered 201 with a building. The building is removed when the test ends.
    private async Task<BuildingSummary> AddAsync(TestDatabase db, string? name) {
        var result = Assert.IsType<ObjectResult>(
            await ControllerFor(db).Add(new NewBuildingRequest { Name = name }, CancellationToken.None));
        Assert.Equal(201, result.StatusCode);
        var building = Assert.IsType<BuildingSummary>(result.Value);
        _addedIds.Add(building.Id);
        return building;
    }

    // Calls POST and returns the error it threw. The test fails if it didn't throw.
    private static Task<ApiError> AddRefusedAsync(TestDatabase db, string? name) =>
        Assert.ThrowsAsync<ApiError>(() =>
            ControllerFor(db).Add(new NewBuildingRequest { Name = name }, CancellationToken.None));

    // Calls DELETE and checks it answered 204.
    private static async Task RemoveAsync(TestDatabase db, int id) =>
        Assert.IsType<NoContentResult>(await ControllerFor(db).Remove(id, CancellationToken.None));

    // Calls DELETE and returns the error it threw. The test fails if it didn't throw.
    private static Task<ApiError> RemoveRefusedAsync(TestDatabase db, int id) =>
        Assert.ThrowsAsync<ApiError>(() => ControllerFor(db).Remove(id, CancellationToken.None));

    // 1 if the building is there, 0 if it isn't.
    private static Task<int> CountAsync(TestDatabase db, int id) =>
        db.ScalarAsync<int>("SELECT COUNT(*) FROM BUILDING WHERE id = @id", new { id });

    // details as the app receives it, for example {"boxes":[{"id":7,"isDeleted":false}]}
    private static string DetailsJson(ApiError error) => JsonSerializer.Serialize(error.Details, JsonSerializerOptions.Web);

    private static string NewName() => BoxTestData.RandomName("test-building-");

    // Master mode (the 403 itself is tested in RequireMasterModeAttributeTests)

    [Fact]
    public void Add_NeedsMasterMode() {
        var add = typeof(BuildingsController).GetMethod(nameof(BuildingsController.Add))!;

        Assert.NotNull(add.GetCustomAttribute<RequireMasterModeAttribute>());
    }

    [Fact]
    public void Remove_NeedsMasterMode() {
        var method = typeof(BuildingsController).GetMethod(nameof(BuildingsController.Remove))!;

        Assert.NotNull(method.GetCustomAttribute<RequireMasterModeAttribute>());
    }

    [Fact]
    public void GetAll_DoesNotNeedMasterMode() {
        // Every employee needs the list for the Building dropdowns, so only adding and removing are locked.
        var getAll = typeof(BuildingsController).GetMethod(nameof(BuildingsController.GetAll))!;

        Assert.Null(getAll.GetCustomAttribute<RequireMasterModeAttribute>());
        Assert.Null(typeof(BuildingsController).GetCustomAttribute<RequireMasterModeAttribute>());
    }

    // Routing

    [Fact]
    public void Add_IsAPost() {
        var add = typeof(BuildingsController).GetMethod(nameof(BuildingsController.Add))!;

        Assert.NotNull(add.GetCustomAttribute<HttpPostAttribute>());
    }

    [Fact]
    public void Remove_IsADeleteOfABuildingNumber() {
        var remove = typeof(BuildingsController).GetMethod(nameof(BuildingsController.Remove))!
            .GetCustomAttribute<HttpDeleteAttribute>();

        Assert.Equal("{id:int}", remove!.Template);
    }

    // POST: 201

    [DatabaseFact]
    public async Task Add_SavesTheTrimmedName() {
        await using var db = await TestDatabase.CreateAsync();
        var name = NewName();

        var building = await AddAsync(db, "  " + name + "  ");

        Assert.Equal(name, building.Name);
        Assert.Equal(name, await db.ScalarAsync<string>("SELECT name FROM BUILDING WHERE id = @id", new { id = building.Id }));
    }

    [DatabaseFact]
    public async Task Add_ReplyIsTheContractsShape() {
        // { "id": 5, "name": "Warehouse 2" }, without the two box counts
        await using var db = await TestDatabase.CreateAsync();

        var building = await AddAsync(db, NewName());
        var json = JsonSerializer.SerializeToElement(building, JsonSerializerOptions.Web);

        Assert.Equal(new[] { "id", "name" }, json.EnumerateObject().Select(p => p.Name));
    }

    [DatabaseFact]
    public async Task Add_NewBuildingIsInTheList_WithNoBoxes() {
        // So it shows up in New Box's Building dropdown right away.
        await using var db = await TestDatabase.CreateAsync();
        var building = await AddAsync(db, NewName());

        var response = Assert.IsType<OkObjectResult>(await ControllerFor(db).GetAll(CancellationToken.None)).Value!;
        var list = Assert.IsAssignableFrom<IEnumerable<BuildingListItem>>(
            response.GetType().GetProperty("buildings")!.GetValue(response));

        var listed = Assert.Single(list, b => b.Id == building.Id);
        Assert.Equal((0, 0), (listed.ActiveBoxCount, listed.DeletedBoxCount));
    }

    [DatabaseFact]
    public async Task Add_NameOfExactly100Characters_IsAllowed() {
        await using var db = await TestDatabase.CreateAsync();
        var name = NewName().PadRight(100, 'x');

        var building = await AddAsync(db, name);

        Assert.Equal(name, building.Name);
    }

    [DatabaseFact]
    public async Task Add_SpacesDoNotCountTowardTheLimit() {
        // 100 characters with spaces around them is 100 after trimming, so it's allowed.
        await using var db = await TestDatabase.CreateAsync();
        var name = NewName().PadRight(100, 'x');

        var building = await AddAsync(db, "   " + name + "   ");

        Assert.Equal(name, building.Name);
    }

    [DatabaseFact]
    public async Task Add_WritesBuildingAdded() {
        await using var db = await TestDatabase.CreateAsync();
        var name = NewName();

        var building = await AddAsync(db, name);

        var row = Assert.Single(await db.RowsAsync());
        Assert.Equal("ADDED", row.ActionType);
        Assert.Equal("BUILDING", row.TargetType);
        Assert.Equal(building.Id, row.TargetId);
        Assert.Equal(name, row.TargetLabel);
        Assert.Equal(db.DeviceId, row.DeviceId);
        Assert.True(row.IsElevated);
        Assert.Null(row.Details);
    }

    // POST: 400

    [DatabaseTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Add_BlankName_Is400(string? name) {
        await using var db = await TestDatabase.CreateAsync();

        var error = await AddRefusedAsync(db, name);

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(BlankName, error.Message);
        Assert.Empty(await db.RowsAsync());
    }

    [DatabaseFact]
    public async Task Add_NameOver100Characters_Is400() {
        await using var db = await TestDatabase.CreateAsync();
        var name = NewName().PadRight(101, 'x');

        var error = await AddRefusedAsync(db, name);

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(LongName, error.Message);
        Assert.Empty(await db.RowsAsync());
    }

    // POST: 409

    [DatabaseFact]
    public async Task Add_SameName_Is409() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var name = NewName();
        await data.BuildingAsync(name);

        var error = await AddRefusedAsync(db, name);

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(NameTaken, error.Message);
    }

    [DatabaseFact]
    public async Task Add_SameNameIgnoringCapitals_Is409() {
        // "storage trailer" is refused when "Storage Trailer" exists.
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var name = NewName();
        await data.BuildingAsync(name);

        var error = await AddRefusedAsync(db, name.ToUpperInvariant());

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(NameTaken, error.Message);
    }

    [DatabaseFact]
    public async Task Add_SameNameWithSpacesAround_Is409() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var name = NewName();
        await data.BuildingAsync(name);

        var error = await AddRefusedAsync(db, "  " + name + " ");

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(NameTaken, error.Message);
    }

    [DatabaseFact]
    public async Task Add_Refused_WritesNoAuditEntry() {
        // The building and its audit entry are saved together or not at all.
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var name = NewName();
        await data.BuildingAsync(name);

        await AddRefusedAsync(db, name);

        Assert.Empty(await db.RowsAsync());
    }

    // DELETE: 204

    [DatabaseFact]
    public async Task Remove_EmptyBuilding_IsGone() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var id = await data.BuildingAsync();

        await RemoveAsync(db, id);

        Assert.Equal(0, await CountAsync(db, id));
    }

    [DatabaseFact]
    public async Task Remove_WritesBuildingPermanentlyDeleted() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var name = NewName();
        var id = await data.BuildingAsync(name);

        await RemoveAsync(db, id);

        var row = Assert.Single(await db.RowsAsync());
        Assert.Equal("PERMANENTLY_DELETED", row.ActionType);
        Assert.Equal("BUILDING", row.TargetType);
        Assert.Equal(id, row.TargetId);
        Assert.Equal(name, row.TargetLabel);
        Assert.Equal(db.DeviceId, row.DeviceId);
        Assert.True(row.IsElevated);
        Assert.Null(row.Details);
    }

    [DatabaseFact]
    public async Task Remove_BoxesInOtherBuildings_DoNotBlockIt() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var id = await data.BuildingAsync();
        var otherId = await data.BuildingAsync();
        await data.BoxAsync(await data.CategoryAsync(), otherId);

        await RemoveAsync(db, id);

        Assert.Equal(0, await CountAsync(db, id));
        Assert.Equal(1, await CountAsync(db, otherId));
    }

    [DatabaseFact]
    public async Task AddThenRemove_LeavesBothAuditEntries() {
        await using var db = await TestDatabase.CreateAsync();
        var building = await AddAsync(db, NewName());

        await RemoveAsync(db, building.Id);

        var rows = await db.RowsAsync();
        Assert.Equal(new[] { "ADDED", "PERMANENTLY_DELETED" }, rows.Select(r => r.ActionType));
        Assert.All(rows, r => Assert.Equal(building.Id, r.TargetId));
    }

    // DELETE: 404

    [DatabaseFact]
    public async Task Remove_MissingBuilding_Is404() {
        await using var db = await TestDatabase.CreateAsync();
        var missingId = await db.ScalarAsync<int>("SELECT COALESCE(MAX(id), 0) + 1000 FROM BUILDING");

        var error = await RemoveRefusedAsync(db, missingId);

        Assert.Equal(404, error.StatusCode);
        Assert.Equal(NoSuchBuilding, error.Message);
        Assert.Empty(await db.RowsAsync());
    }

    [DatabaseFact]
    public async Task Remove_Twice_SecondIs404() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var id = await data.BuildingAsync();
        await RemoveAsync(db, id);

        var error = await RemoveRefusedAsync(db, id);

        Assert.Equal(404, error.StatusCode);
        Assert.Equal(NoSuchBuilding, error.Message);
    }

    // DELETE: 409 (D-042, D-204)

    [DatabaseFact]
    public async Task Remove_WithBoxes_Is409_ListingEveryBoxInOrder() {
        // Active boxes, racked or not, and soft-deleted ones all block it, sorted by box number.
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var id = await data.BuildingAsync();
        var categoryId = await data.CategoryAsync();
        var racked = await data.BoxAsync(categoryId, id, isRacked: true);
        var deleted = await data.BoxAsync(categoryId, id);
        var unracked = await data.BoxAsync(categoryId, id, isRacked: false);
        await data.SoftDeleteAsync(deleted, db.EmployeeId);

        var error = await RemoveRefusedAsync(db, id);

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(InUse, error.Message);
        Assert.Equal(
            $$"""{"boxes":[{"id":{{racked}},"isDeleted":false},{"id":{{deleted}},"isDeleted":true},{"id":{{unracked}},"isDeleted":false}]}""",
            DetailsJson(error));
    }

    [DatabaseFact]
    public async Task Remove_OnlySoftDeletedBoxes_StillBlocksIt() {
        // A soft-deleted box can be restored, so it still needs its building (D-042).
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var id = await data.BuildingAsync();
        var boxId = await data.BoxAsync(await data.CategoryAsync(), id);
        await data.SoftDeleteAsync(boxId, db.EmployeeId);

        var error = await RemoveRefusedAsync(db, id);

        Assert.Equal(409, error.StatusCode);
        Assert.Equal($$"""{"boxes":[{"id":{{boxId}},"isDeleted":true}]}""", DetailsJson(error));
    }

    [DatabaseFact]
    public async Task Remove_Refused_KeepsTheBuildingAndWritesNoAuditEntry() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var id = await data.BuildingAsync();
        await data.BoxAsync(await data.CategoryAsync(), id);

        await RemoveRefusedAsync(db, id);

        Assert.Equal(1, await CountAsync(db, id));
        Assert.Empty(await db.RowsAsync());
    }

    [DatabaseFact]
    public async Task Remove_WorksOnceTheLastBoxIsGone() {
        await using var db = await TestDatabase.CreateAsync();
        await using var data = new BoxTestData(db);
        var id = await data.BuildingAsync();
        var boxId = await data.BoxAsync(await data.CategoryAsync(), id);
        await RemoveRefusedAsync(db, id);

        await db.ExecuteAsync("DELETE FROM BOX WHERE id = @boxId", new { boxId });
        await RemoveAsync(db, id);

        Assert.Equal(0, await CountAsync(db, id));
    }
}
