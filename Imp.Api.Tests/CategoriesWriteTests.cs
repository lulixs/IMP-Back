using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Imp.Api.Controllers;
using Imp.Api.Data;
using Imp.Api.Errors;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Imp.Api.Tests;

// Tests for POST, PUT, and DELETE /api/categories (docs/api/categories.md): the name rules, the 409s, the
// audit entries, and Master mode for delete. They call the controller directly with a session token's claims,
// against the Docker database. If the database is not running they are skipped, like the other database tests.
// GET /api/categories has its own tests in CategoriesControllerTests.
//
// Every category these tests create has a random name starting with the same prefix, and the boxes they
// create belong to the test's own employee, so CategoryScope can remove all of it at the end.
//
// The error JSON (status, sentence, "details") is written by the exception handler in Program.cs, which these
// tests do not run. They check the ApiError the controller throws.
public class CategoriesWriteTests {
    private const string EnterAName = "Enter a category name.";
    private const string NameTooLong = "Category names can be at most 100 characters.";
    private const string NeedsALetter = "A category name needs at least one letter.";
    private const string OneEmoji = "Choose one emoji for the symbol.";
    private const string NameTaken = "A category with this name already exists. Choose another name.";
    private const string DoesNotExist = "This category doesn't exist.";
    private const string BoxesStillUseIt =
        "Boxes still use this category. Move the active boxes to another category. Restore and move the deleted boxes, or delete them permanently.";
    private const string TurnOnMasterModeFirst = "Turn on Master mode first.";

    // Setup

    // Everything one test needs: its own employee and tablet (from TestDatabase), a controller that sees the
    // request as coming from them, helpers to make categories and boxes, and cleanup of all of it.
    private sealed class CategoryScope : IAsyncDisposable {
        public TestDatabase Db { get; private set; } = null!;
        // Starts every category name this test makes. Letters first, so it is a valid name.
        public string Prefix { get; } = "tc" + Guid.NewGuid().ToString("N")[..16];

        private readonly List<int> _boxIds = new();
        private int? _buildingId;

        public static async Task<CategoryScope> CreateAsync() {
            var scope = new CategoryScope { Db = await TestDatabase.CreateAsync() };
            // The tablet has an employee signed in, as it would for any request with a session token
            await scope.Db.ExecuteAsync(
                "UPDATE DEVICE SET active_employee_id = @employeeId WHERE id = @deviceId",
                new { employeeId = scope.Db.EmployeeId, deviceId = scope.Db.DeviceId });
            return scope;
        }

        // A name that belongs to this test. Exactly [length] characters when a length is given.
        public string Name(string label = "", int? length = null) {
            var name = (Prefix + " " + label).Trim();
            return length is null ? name : name + new string('x', length.Value - name.Length);
        }

        private ClaimsPrincipal Principal() => new(new ClaimsIdentity(new[] {
            new Claim(TokenClaims.Kind, TokenClaims.SessionKind),
            new Claim(TokenClaims.EmployeeId, Db.EmployeeId.ToString()),
            new Claim(TokenClaims.DeviceId, Db.DeviceId.ToString()),
        }, "test"));

        public CategoriesController Controller() =>
            new(new MySqlConnectionFactory(TestDatabase.ConnectionString)) {
                ControllerContext = new ControllerContext {
                    HttpContext = new DefaultHttpContext { User = Principal() }
                }
            };

        // Builds the request the way the app sends it, so this works whether the request is a class or a record
        public static NewCategoryRequest NewRequest(string? name, string? symbol = null) =>
            JsonSerializer.Deserialize<NewCategoryRequest>(
                JsonSerializer.Serialize(new { name, symbol }), JsonSerializerOptions.Web)!;

        public static EditCategoryRequest EditRequest(string? name, string? symbol = null) =>
            JsonSerializer.Deserialize<EditCategoryRequest>(
                JsonSerializer.Serialize(new { name, symbol }), JsonSerializerOptions.Web)!;

        public Task SetMasterModeAsync(bool on) =>
            Db.ExecuteAsync("UPDATE DEVICE SET is_elevated = @on WHERE id = @deviceId",
                new { on, deviceId = Db.DeviceId });

        // A category added straight into the database, as if it had been there already
        public Task<int> AddCategoryAsync(string name, string? symbol = null) =>
            Db.ScalarAsync<int>(
                "INSERT INTO CATEGORY (name, symbol) VALUES (@name, @symbol); SELECT LAST_INSERT_ID();",
                new { name, symbol });

        // A box in the category. Deleted ones are soft-deleted (deleted_at set), racked or not.
        public async Task<int> AddBoxAsync(int categoryId, bool deleted = false, bool racked = true) {
            _buildingId ??= await Db.ScalarAsync<int>(
                "INSERT INTO BUILDING (name) VALUES (@name); SELECT LAST_INSERT_ID();",
                new { name = "test-building-" + Guid.NewGuid().ToString("N") });
            var id = await Db.ScalarAsync<int>(
                """
                INSERT INTO BOX (category_id, building_id, shelf_letter, shelf_level, fullness, is_racked,
                                 racked_since, created_by, deleted_at, deleted_by)
                VALUES (@categoryId, @buildingId, 'A', 1, 'FULL', @racked, CURDATE(), @employeeId,
                        @deletedAt, @deletedBy);
                SELECT LAST_INSERT_ID();
                """,
                new {
                    categoryId, buildingId = _buildingId, racked, employeeId = Db.EmployeeId,
                    deletedAt = deleted ? DateTime.UtcNow : (DateTime?)null,
                    deletedBy = deleted ? Db.EmployeeId : (int?)null,
                });
            _boxIds.Add(id);
            return id;
        }

        public Task DeleteBoxAsync(int boxId) =>
            Db.ExecuteAsync("DELETE FROM BOX WHERE id = @boxId", new { boxId });

        // The category with this name, or null
        public Task<CategorySummary?> FindAsync(string name) => FindWhereAsync("name = @name", new { name });

        public Task<CategorySummary?> FindByIdAsync(int id) => FindWhereAsync("id = @id", new { id });

        private async Task<CategorySummary?> FindWhereAsync(string where, object parameters) {
            var rows = await Dapper.SqlMapper.QueryAsync<CategorySummary>(
                Db.Connection, $"SELECT id, name, symbol FROM CATEGORY WHERE {where}", parameters);
            return rows.SingleOrDefault();
        }

        // How many categories this test's names have made. Only these are counted, because other test classes
        // add and remove categories at the same time.
        public Task<int> CountMineAsync() =>
            Db.ScalarAsync<int>("SELECT COUNT(*) FROM CATEGORY WHERE name LIKE @like", new { like = Prefix + "%" });

        public async ValueTask DisposeAsync() {
            // Boxes first, they point at the categories and at the employee. TestDatabase removes the employee.
            try {
                if (_boxIds.Count > 0)
                    await Db.ExecuteAsync("DELETE FROM BOX WHERE id IN @ids", new { ids = _boxIds.ToArray() });
                // Find this test's categories with a plain read, then delete them by id. A DELETE ... WHERE name LIKE
                // locks a range of the name index, which can catch another test's category while that test adds a
                // box to it, and MySQL then stops one of them as a deadlock.
                var categoryIds = (await Dapper.SqlMapper.QueryAsync<int>(
                    Db.Connection, "SELECT id FROM CATEGORY WHERE name LIKE @like", new { like = Prefix + "%" })).ToArray();
                if (categoryIds.Length > 0) {
                    await Db.ExecuteAsync("DELETE FROM BOX WHERE category_id IN @ids", new { ids = categoryIds });
                    await Db.ExecuteAsync("DELETE FROM CATEGORY WHERE id IN @ids", new { ids = categoryIds });
                }
                if (_buildingId is not null)
                    await Db.ExecuteAsync("DELETE FROM BUILDING WHERE id = @id", new { id = _buildingId });
            } catch {
                // Best effort. Names are random, so a leftover never collides with another test.
            }
            await Db.DisposeAsync();
        }
    }

    // What POST returns on success
    private static CategorySummary Created(IActionResult result) {
        var created = Assert.IsType<ObjectResult>(result);
        Assert.Equal(201, created.StatusCode);
        return Assert.IsType<CategorySummary>(created.Value);
    }

    // The "details" the 409 carries, as the JSON the app would receive
    private static string DetailsJson(ApiError error) =>
        JsonSerializer.Serialize(error.Details, JsonSerializerOptions.Web);

    private static Task<ApiError> AddFailsAsync(CategoryScope s, string? name, string? symbol = null) =>
        Assert.ThrowsAsync<ApiError>(() =>
            s.Controller().AddCategory(CategoryScope.NewRequest(name, symbol), CancellationToken.None));

    // What PUT returns on success
    private static CategorySummary Saved(IActionResult result) =>
        Assert.IsType<CategorySummary>(Assert.IsType<OkObjectResult>(result).Value);

    private static async Task<CategorySummary> EditAsync(CategoryScope s, int id, string? name, string? symbol) =>
        Saved(await s.Controller().EditCategory(id, CategoryScope.EditRequest(name, symbol), CancellationToken.None));

    private static Task<ApiError> EditFailsAsync(CategoryScope s, int id, string? name, string? symbol = null) =>
        Assert.ThrowsAsync<ApiError>(() =>
            s.Controller().EditCategory(id, CategoryScope.EditRequest(name, symbol), CancellationToken.None));

    // The changes in an EDITED entry's details, as (field, from, to)
    private static List<(string Field, string? From, string? To)> Changes(string? details) {
        Assert.NotNull(details);
        using var doc = JsonDocument.Parse(details!);
        return doc.RootElement.GetProperty("changes").EnumerateArray()
            .Select(c => (c.GetProperty("field").GetString()!, c.GetProperty("from").GetString(),
                c.GetProperty("to").GetString()))
            .ToList();
    }

    private static Task<ApiError> DeleteFailsAsync(CategoryScope s, int id) =>
        Assert.ThrowsAsync<ApiError>(() => s.Controller().DeleteCategory(id, CancellationToken.None));

    // What the filter and the endpoint did for one DELETE request
    private sealed class FilterOutcome {
        public bool EndpointReached { get; set; }
        public Exception? Error { get; set; }
        public IActionResult? Result { get; set; }
    }

    // Sends DELETE /api/categories/{id} through the [RequireMasterMode] filter that is actually on the method,
    // then into the real endpoint if the filter lets it through.
    private static async Task<FilterOutcome> DeleteThroughFilterAsync(CategoryScope s, int categoryId) {
        var attribute = typeof(CategoriesController)
            .GetMethod(nameof(CategoriesController.DeleteCategory))!
            .GetCustomAttribute<RequireMasterModeAttribute>();
        Assert.NotNull(attribute);

        var services = new ServiceCollection()
            .AddSingleton<IDbConnectionFactory>(new MySqlConnectionFactory(TestDatabase.ConnectionString))
            .BuildServiceProvider();
        var controller = s.Controller();
        var http = new DefaultHttpContext { User = controller.User, RequestServices = services };
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var executing = new ActionExecutingContext(
            actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), controller);

        var outcome = new FilterOutcome();
        async Task<ActionExecutedContext> Endpoint() {
            outcome.EndpointReached = true;
            outcome.Result = await controller.DeleteCategory(categoryId, CancellationToken.None);
            return new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), controller);
        }

        try {
            await attribute!.OnActionExecutionAsync(executing, Endpoint);
        } catch (Exception ex) {
            outcome.Error = ex;
        }
        return outcome;
    }

    // POST: adding a category

    // A valid name and symbol: 201 with the new category, and the row is in the database.
    [DatabaseFact]
    public async Task Add_NameAndSymbol_Returns201WithTheNewCategory() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Spring Decor");

        var category = Created(await s.Controller()
            .AddCategory(CategoryScope.NewRequest(name, "🌷"), CancellationToken.None));

        Assert.True(category.Id > 0);
        Assert.Equal(name, category.Name);
        Assert.Equal("🌷", category.Symbol);
        var row = await s.FindByIdAsync(category.Id);
        Assert.NotNull(row);
        Assert.Equal(name, row!.Name);
        Assert.Equal("🌷", row.Symbol);
    }

    // The body has only id, name and symbol. The two box counts are only in GET /api/categories.
    [DatabaseFact]
    public async Task Add_ResponseHasNoBoxCounts() {
        await using var s = await CategoryScope.CreateAsync();

        var category = Created(await s.Controller()
            .AddCategory(CategoryScope.NewRequest(s.Name("Plain"), "🌷"), CancellationToken.None));

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(category, JsonSerializerOptions.Web));
        Assert.Equal(new[] { "id", "name", "symbol" },
            json.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray());
    }

    // The symbol is optional. Missing, null, or blank all store null.
    [DatabaseTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Add_NoSymbol_StoresNull(string? symbol) {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("No symbol");

        var category = Created(await s.Controller()
            .AddCategory(CategoryScope.NewRequest(name, symbol), CancellationToken.None));

        Assert.Null(category.Symbol);
        Assert.Null((await s.FindAsync(name))!.Symbol);
    }

    // Spaces around the name and the symbol are removed before they are saved.
    [DatabaseFact]
    public async Task Add_TrimsTheNameAndTheSymbol() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Trimmed");

        var category = Created(await s.Controller()
            .AddCategory(CategoryScope.NewRequest("   " + name + "  ", "  🌷 "), CancellationToken.None));

        Assert.Equal(name, category.Name);
        Assert.Equal("🌷", category.Symbol);
        var row = await s.FindAsync(name);
        Assert.NotNull(row);
        Assert.Equal("🌷", row!.Symbol);
    }

    // A name may have digits and symbols as long as it has a letter.
    [DatabaseFact]
    public async Task Add_NameWithDigitsAndALetter_IsAccepted() {
        await using var s = await CategoryScope.CreateAsync();

        var category = Created(await s.Controller()
            .AddCategory(CategoryScope.NewRequest(s.Name("2024 Decor!"), null), CancellationToken.None));

        Assert.Equal(s.Name("2024 Decor!"), category.Name);
    }

    // The longest name is 100 characters.
    [DatabaseFact]
    public async Task Add_NameOf100Characters_IsAccepted() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name(length: 100);
        Assert.Equal(100, name.Length);

        var category = Created(await s.Controller()
            .AddCategory(CategoryScope.NewRequest(name, null), CancellationToken.None));

        Assert.Equal(name, (await s.FindByIdAsync(category.Id))!.Name);
    }

    // 101 characters is a 400, and nothing is saved.
    [DatabaseFact]
    public async Task Add_NameOf101Characters_Returns400() {
        await using var s = await CategoryScope.CreateAsync();
        var before = await s.CountMineAsync();

        var error = await AddFailsAsync(s, s.Name(length: 101));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(NameTooLong, error.Message);
        Assert.Equal(before, await s.CountMineAsync());
    }

    // Spaces do not count toward the 100, because the name is trimmed first.
    [DatabaseFact]
    public async Task Add_100CharactersPlusSpaces_IsAccepted() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name(length: 100);

        var category = Created(await s.Controller()
            .AddCategory(CategoryScope.NewRequest("  " + name + "  ", null), CancellationToken.None));

        Assert.Equal(name, category.Name);
    }

    // No name, or only spaces: 400 "Enter a category name." and nothing is saved.
    [DatabaseTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Add_MissingOrBlankName_Returns400(string? name) {
        await using var s = await CategoryScope.CreateAsync();
        var before = await s.CountMineAsync();

        var error = await AddFailsAsync(s, name);

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(EnterAName, error.Message);
        Assert.Null(error.Code);
        Assert.Equal(before, await s.CountMineAsync());
    }

    // A request with no body at all is the same as a missing name, not a crash.
    [DatabaseFact]
    public async Task Add_NoBody_Returns400() {
        await using var s = await CategoryScope.CreateAsync();

        var error = await Assert.ThrowsAsync<ApiError>(() =>
            s.Controller().AddCategory(null!, CancellationToken.None));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(EnterAName, error.Message);
    }

    // A name with no letter is a 400, because box search would take it for a box number (D-199).
    [DatabaseTheory]
    [InlineData("2024")]
    [InlineData("123 456")]
    [InlineData("!!! 42")]
    [InlineData("- - -")]
    public async Task Add_NameWithNoLetter_Returns400(string name) {
        await using var s = await CategoryScope.CreateAsync();
        var before = await s.CountMineAsync();

        var error = await AddFailsAsync(s, name);

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(NeedsALetter, error.Message);
        Assert.Null(await s.FindAsync(name));
        Assert.Equal(before, await s.CountMineAsync());
    }

    // The symbol can be at most 16 characters.
    [DatabaseFact]
    public async Task Add_SymbolOf16Characters_IsAccepted() {
        await using var s = await CategoryScope.CreateAsync();
        var symbol = new string('x', 16);

        var category = Created(await s.Controller()
            .AddCategory(CategoryScope.NewRequest(s.Name("Sixteen"), symbol), CancellationToken.None));

        Assert.Equal(symbol, (await s.FindByIdAsync(category.Id))!.Symbol);
    }

    [DatabaseFact]
    public async Task Add_SymbolOf17Characters_Returns400() {
        await using var s = await CategoryScope.CreateAsync();
        var before = await s.CountMineAsync();

        var error = await AddFailsAsync(s, s.Name("Seventeen"), new string('x', 17));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(OneEmoji, error.Message);
        Assert.Equal(before, await s.CountMineAsync());
    }

    // Spaces around a 16-character symbol do not count, because it is trimmed first.
    [DatabaseFact]
    public async Task Add_SymbolOf16CharactersWithSpaces_IsAccepted() {
        await using var s = await CategoryScope.CreateAsync();
        var symbol = new string('x', 16);

        var category = Created(await s.Controller()
            .AddCategory(CategoryScope.NewRequest(s.Name("Padded symbol"), "  " + symbol + "  "), CancellationToken.None));

        Assert.Equal(symbol, category.Symbol);
    }

    // When the name and the symbol are both wrong, the name's sentence comes first, as in the contract's table.
    [DatabaseFact]
    public async Task Add_BadNameAndBadSymbol_ReportsTheNameFirst() {
        await using var s = await CategoryScope.CreateAsync();

        var error = await AddFailsAsync(s, "", new string('x', 17));

        Assert.Equal(EnterAName, error.Message);
    }

    // POST: 409 for a name that is taken

    // The same name again is a 409 with the contract's sentence, and only the first category exists.
    [DatabaseFact]
    public async Task Add_SameNameAgain_Returns409() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Twice");
        Created(await s.Controller().AddCategory(CategoryScope.NewRequest(name, "🌷"), CancellationToken.None));
        var before = await s.CountMineAsync();

        var error = await AddFailsAsync(s, name, "🎄");

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(NameTaken, error.Message);
        Assert.Null(error.Code);
        Assert.Equal(before, await s.CountMineAsync());
        Assert.Equal("🌷", (await s.FindAsync(name))!.Symbol);
    }

    // Capital letters do not make a different name: Coats and coats and COATS are the same.
    [DatabaseTheory]
    [InlineData("lower")]
    [InlineData("upper")]
    public async Task Add_SameNameInOtherCapitals_Returns409(string which) {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Mixed Case Coats");
        await s.AddCategoryAsync(name);
        var other = which == "lower" ? name.ToLowerInvariant() : name.ToUpperInvariant();
        Assert.NotEqual(name, other);

        var error = await AddFailsAsync(s, other);

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(NameTaken, error.Message);
    }

    // The name is trimmed before it is compared, so spaces do not make a new name.
    [DatabaseFact]
    public async Task Add_SameNameWithSpaces_Returns409() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Spaced");
        await s.AddCategoryAsync(name);

        var error = await AddFailsAsync(s, "  " + name + "  ");

        Assert.Equal(409, error.StatusCode);
    }

    // A name that only starts the same way, or contains the other one, is a different name.
    [DatabaseFact]
    public async Task Add_NameThatOnlyOverlaps_IsAccepted() {
        await using var s = await CategoryScope.CreateAsync();
        await s.AddCategoryAsync(s.Name("Coats"));

        Created(await s.Controller().AddCategory(CategoryScope.NewRequest(s.Name("Coats and Hats"), null), CancellationToken.None));
        Created(await s.Controller().AddCategory(CategoryScope.NewRequest(s.Name("Coat"), null), CancellationToken.None));
    }

    // Two employees adding the same name at the same moment: one gets 201, the other 409. Not a 500.
    [DatabaseFact]
    public async Task Add_SameNameAtTheSameTime_OneWinsAndTheOtherGets409() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Race");

        async Task<object> TryAdd() {
            try {
                return await s.Controller().AddCategory(CategoryScope.NewRequest(name, null), CancellationToken.None);
            } catch (ApiError error) {
                return error;
            }
        }
        var results = await Task.WhenAll(TryAdd(), TryAdd(), TryAdd());

        Assert.Single(results.OfType<ObjectResult>());
        var errors = results.OfType<ApiError>().ToList();
        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.Equal(409, e.StatusCode));
        Assert.All(errors, e => Assert.Equal(NameTaken, e.Message));
        Assert.NotNull(await s.FindAsync(name));
    }

    // POST: the audit entry

    // One CATEGORY ADDED entry, labeled with the name (not the id), with no details, for this employee and tablet.
    [DatabaseFact]
    public async Task Add_WritesOneCategoryAddedEntry() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Spring Decor");

        var category = Created(await s.Controller()
            .AddCategory(CategoryScope.NewRequest(name, "🌷"), CancellationToken.None));

        var row = Assert.Single(await s.Db.RowsAsync());
        Assert.Equal("ADDED", row.ActionType);
        Assert.Equal("CATEGORY", row.TargetType);
        Assert.Equal(category.Id, row.TargetId);
        Assert.Equal(name, row.TargetLabel);
        Assert.Null(row.Details);
        Assert.Equal(s.Db.EmployeeId, row.EmployeeId);
        Assert.Equal(s.Db.DeviceId, row.DeviceId);
        Assert.False(row.IsElevated);
    }

    // The label is the trimmed name.
    [DatabaseFact]
    public async Task Add_LabelIsTheTrimmedName() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Label");

        await s.Controller().AddCategory(CategoryScope.NewRequest("  " + name + " ", null), CancellationToken.None);

        Assert.Equal(name, Assert.Single(await s.Db.RowsAsync()).TargetLabel);
    }

    // Any employee can add a category, but the entry records whether Master mode was on for the tablet.
    [DatabaseFact]
    public async Task Add_WithMasterModeOn_RecordsItInTheEntry() {
        await using var s = await CategoryScope.CreateAsync();
        await s.SetMasterModeAsync(true);

        await s.Controller().AddCategory(CategoryScope.NewRequest(s.Name("Elevated"), null), CancellationToken.None);

        Assert.True(Assert.Single(await s.Db.RowsAsync()).IsElevated);
    }

    // Master mode is not needed to add: with it off, adding works.
    [DatabaseFact]
    public async Task Add_WithMasterModeOff_Works() {
        await using var s = await CategoryScope.CreateAsync();
        await s.SetMasterModeAsync(false);

        Created(await s.Controller().AddCategory(CategoryScope.NewRequest(s.Name("Anyone"), null), CancellationToken.None));
    }

    // A 400 or a 409 writes no entry and saves no category.
    [DatabaseFact]
    public async Task Add_Refused_WritesNoAuditEntry() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Taken");
        await s.AddCategoryAsync(name);

        await AddFailsAsync(s, "");          // 400
        await AddFailsAsync(s, name);        // 409

        Assert.Empty(await s.Db.RowsAsync());
    }

    // POST is not Master only, and neither are the other endpoints except DELETE (Story_24).
    [Fact]
    public void OnlyDeleteNeedsMasterMode() {
        foreach (var name in new[] {
            nameof(CategoriesController.GetAll), nameof(CategoriesController.AddCategory),
            nameof(CategoriesController.EditCategory) }) {
            var method = typeof(CategoriesController).GetMethod(name)!;
            Assert.Null(method.GetCustomAttribute<RequireMasterModeAttribute>());
        }
        Assert.Null(typeof(CategoriesController).GetCustomAttribute<RequireMasterModeAttribute>());
        Assert.NotNull(typeof(CategoriesController).GetMethod(nameof(CategoriesController.DeleteCategory))!
            .GetCustomAttribute<RequireMasterModeAttribute>());
    }

    // PUT: editing a category

    // A new name and symbol: 200 with the saved category, and the row is changed.
    [DatabaseFact]
    public async Task Edit_NameAndSymbol_Returns200AndSavesThem() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Spring Decor"), "🌷");
        var name = s.Name("Spring Decorations");

        var category = await EditAsync(s, id, name, "🌼");

        Assert.Equal(id, category.Id);
        Assert.Equal(name, category.Name);
        Assert.Equal("🌼", category.Symbol);
        var row = await s.FindByIdAsync(id);
        Assert.Equal(name, row!.Name);
        Assert.Equal("🌼", row.Symbol);
    }

    // The body has only id, name and symbol, like POST.
    [DatabaseFact]
    public async Task Edit_ResponseHasNoBoxCounts() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Plain"));

        var category = await EditAsync(s, id, s.Name("Plainer"), null);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(category, JsonSerializerOptions.Web));
        Assert.Equal(new[] { "id", "name", "symbol" },
            json.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray());
    }

    // A null or blank symbol removes the symbol.
    [DatabaseTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Edit_NoSymbol_RemovesIt(string? symbol) {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Coats");
        var id = await s.AddCategoryAsync(name, "🧥");

        var category = await EditAsync(s, id, name, symbol);

        Assert.Null(category.Symbol);
        Assert.Null((await s.FindByIdAsync(id))!.Symbol);
    }

    // Spaces around the name and the symbol are removed before they are saved.
    [DatabaseFact]
    public async Task Edit_TrimsTheNameAndTheSymbol() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Before"));
        var name = s.Name("After");

        var category = await EditAsync(s, id, "  " + name + "  ", " 🌷 ");

        Assert.Equal(name, category.Name);
        Assert.Equal("🌷", category.Symbol);
        Assert.Equal(name, (await s.FindByIdAsync(id))!.Name);
    }

    // The name rules are the same as POST's, with the same sentences, and nothing is saved.
    [DatabaseTheory]
    [InlineData(null, EnterAName)]
    [InlineData("", EnterAName)]
    [InlineData("   ", EnterAName)]
    [InlineData("2024", NeedsALetter)]
    [InlineData("#12 - 3", NeedsALetter)]
    public async Task Edit_BadName_Returns400(string? name, string sentence) {
        await using var s = await CategoryScope.CreateAsync();
        var original = s.Name("Original");
        var id = await s.AddCategoryAsync(original);

        var error = await EditFailsAsync(s, id, name);

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(sentence, error.Message);
        Assert.Equal(original, (await s.FindByIdAsync(id))!.Name);
    }

    // 100 characters is the most a name can have, so 101 is refused.
    [DatabaseFact]
    public async Task Edit_NameOf101Characters_Returns400() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Short"));

        Assert.Equal(NameTooLong, (await EditFailsAsync(s, id, s.Name(length: 101))).Message);
        Assert.Equal(s.Name(length: 100), (await EditAsync(s, id, s.Name(length: 100), null)).Name);
    }

    // A symbol over 16 characters is refused.
    [DatabaseFact]
    public async Task Edit_SymbolOf17Characters_Returns400() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Coats");
        var id = await s.AddCategoryAsync(name, "🧥");

        var error = await EditFailsAsync(s, id, name, new string('x', 17));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(OneEmoji, error.Message);
        Assert.Equal("🧥", (await s.FindByIdAsync(id))!.Symbol);
    }

    // An id with no category is a 404.
    [DatabaseFact]
    public async Task Edit_MissingCategory_Returns404() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Gone"));
        await s.Db.ExecuteAsync("DELETE FROM CATEGORY WHERE id = @id", new { id });

        var error = await EditFailsAsync(s, id, s.Name("Back"));

        Assert.Equal(404, error.StatusCode);
        Assert.Equal(DoesNotExist, error.Message);
    }

    // Another category's name, in any capitals, is a 409, and nothing changes.
    [DatabaseTheory]
    [InlineData("same")]
    [InlineData("upper")]
    [InlineData("lower")]
    public async Task Edit_NameOfAnotherCategory_Returns409(string which) {
        await using var s = await CategoryScope.CreateAsync();
        var taken = s.Name("Coats");
        await s.AddCategoryAsync(taken);
        var original = s.Name("Jackets");
        var id = await s.AddCategoryAsync(original);
        var name = which switch { "upper" => taken.ToUpperInvariant(), "lower" => taken.ToLowerInvariant(), _ => taken };

        var error = await EditFailsAsync(s, id, name);

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(NameTaken, error.Message);
        Assert.Equal(original, (await s.FindByIdAsync(id))!.Name);
    }

    // A category may keep its own name while its symbol changes.
    [DatabaseFact]
    public async Task Edit_KeepsItsOwnName_Works() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Coats");
        var id = await s.AddCategoryAsync(name, "🧥");

        var category = await EditAsync(s, id, name, "🧣");

        Assert.Equal(name, category.Name);
        Assert.Equal("🧣", category.Symbol);
    }

    // Changing only the capitals of its own name is not a clash with itself, and counts as a change.
    [DatabaseFact]
    public async Task Edit_ChangesOnlyCapitals_SavesAndLogsIt() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("winter coats");
        var id = await s.AddCategoryAsync(name);
        var upper = name.ToUpperInvariant();

        Assert.Equal(upper, (await EditAsync(s, id, upper, null)).Name);
        Assert.Equal(upper, (await s.FindByIdAsync(id))!.Name);
        Assert.Equal(new[] { ("name", (string?)name, (string?)upper) }, Changes(Assert.Single(await s.Db.RowsAsync()).Details));
    }

    // PUT: the audit entry

    // One CATEGORY EDITED entry, labeled with the new name, listing both changes from old to new (D-196).
    [DatabaseFact]
    public async Task Edit_WritesOneEditedEntryWithTheChanges() {
        await using var s = await CategoryScope.CreateAsync();
        var oldName = s.Name("Spring Decor");
        var id = await s.AddCategoryAsync(oldName, "🌷");
        var newName = s.Name("Spring Decorations");

        await EditAsync(s, id, newName, null);

        var row = Assert.Single(await s.Db.RowsAsync());
        Assert.Equal("EDITED", row.ActionType);
        Assert.Equal("CATEGORY", row.TargetType);
        Assert.Equal(id, row.TargetId);
        Assert.Equal(newName, row.TargetLabel);
        Assert.Equal(s.Db.EmployeeId, row.EmployeeId);
        Assert.Equal(s.Db.DeviceId, row.DeviceId);
        Assert.False(row.IsElevated);
        Assert.Equal(new[] { ("name", (string?)oldName, (string?)newName), ("symbol", "🌷", null) }, Changes(row.Details));
    }

    // Only the fields that changed are listed.
    [DatabaseFact]
    public async Task Edit_OnlyTheSymbol_ListsOnlyTheSymbol() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Coats");
        var id = await s.AddCategoryAsync(name);

        await EditAsync(s, id, name, "🧥");

        Assert.Equal(new[] { ("symbol", (string?)null, (string?)"🧥") }, Changes(Assert.Single(await s.Db.RowsAsync()).Details));
    }

    // A save that changes nothing comes back as it was and writes no entry.
    [DatabaseFact]
    public async Task Edit_NothingChanged_WritesNoEntry() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Coats");
        var id = await s.AddCategoryAsync(name, "🧥");

        var category = await EditAsync(s, id, " " + name + " ", "🧥");

        Assert.Equal(name, category.Name);
        Assert.Equal("🧥", category.Symbol);
        Assert.Empty(await s.Db.RowsAsync());
    }

    // A 400, 404, or 409 writes no entry.
    [DatabaseFact]
    public async Task Edit_Refused_WritesNoAuditEntry() {
        await using var s = await CategoryScope.CreateAsync();
        var taken = s.Name("Taken");
        await s.AddCategoryAsync(taken);
        var id = await s.AddCategoryAsync(s.Name("Mine"));

        await EditFailsAsync(s, id, "");           // 400
        await EditFailsAsync(s, id, taken);        // 409
        await EditFailsAsync(s, int.MaxValue, s.Name("Nobody"));  // 404

        Assert.Empty(await s.Db.RowsAsync());
    }

    // Any employee can edit, and the entry records whether Master mode was on for the tablet.
    [DatabaseTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Edit_AnyEmployee_RecordsMasterModeInTheEntry(bool masterMode) {
        await using var s = await CategoryScope.CreateAsync();
        await s.SetMasterModeAsync(masterMode);
        var id = await s.AddCategoryAsync(s.Name("Before"));

        await EditAsync(s, id, s.Name("After"), null);

        Assert.Equal(masterMode, Assert.Single(await s.Db.RowsAsync()).IsElevated);
    }

    // Boxes keep the category's id, so they show the new name at once.
    [DatabaseFact]
    public async Task Edit_BoxesKeepTheCategory() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Before"));
        var box = await s.AddBoxAsync(id);

        await EditAsync(s, id, s.Name("After"), null);

        Assert.Equal(id, await s.Db.ScalarAsync<int>("SELECT category_id FROM BOX WHERE id = @box", new { box }));
    }

    // DELETE: Master mode

    // Master mode off: 403 "Turn on Master mode first.", the endpoint never runs, and the category is still there.
    [DatabaseFact]
    public async Task Delete_WithMasterModeOff_Returns403AndKeepsTheCategory() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Protected"));
        await s.SetMasterModeAsync(false);

        var outcome = await DeleteThroughFilterAsync(s, id);

        var error = Assert.IsType<ApiError>(outcome.Error);
        Assert.Equal(403, error.StatusCode);
        Assert.Equal(TurnOnMasterModeFirst, error.Message);
        Assert.Null(error.Code);
        Assert.False(outcome.EndpointReached);
        Assert.NotNull(await s.FindByIdAsync(id));
        Assert.Empty(await s.Db.RowsAsync());
    }

    // A tablet that has never turned Master mode on is refused the same way.
    [DatabaseFact]
    public async Task Delete_OnANewTablet_Returns403() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("New tablet"));

        var outcome = await DeleteThroughFilterAsync(s, id);

        Assert.Equal(403, Assert.IsType<ApiError>(outcome.Error).StatusCode);
        Assert.NotNull(await s.FindByIdAsync(id));
    }

    // With Master mode off the answer is 403 even for a category that does not exist, so it says nothing about what exists.
    [DatabaseFact]
    public async Task Delete_WithMasterModeOff_Returns403EvenForAMissingCategory() {
        await using var s = await CategoryScope.CreateAsync();

        var outcome = await DeleteThroughFilterAsync(s, int.MaxValue);

        Assert.Equal(403, Assert.IsType<ApiError>(outcome.Error).StatusCode);
        Assert.False(outcome.EndpointReached);
    }

    // Master mode off also refuses a category that boxes use, with 403 and not the 409.
    [DatabaseFact]
    public async Task Delete_WithMasterModeOff_Returns403NotTheBoxesConflict() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("In use, locked"));
        await s.AddBoxAsync(id);

        var outcome = await DeleteThroughFilterAsync(s, id);

        Assert.Equal(403, Assert.IsType<ApiError>(outcome.Error).StatusCode);
    }

    // Master mode on: the request gets through the filter and the category is deleted, with 204 and no body.
    [DatabaseFact]
    public async Task Delete_WithMasterModeOn_Returns204AndRemovesTheCategory() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Unused"));
        await s.SetMasterModeAsync(true);

        var outcome = await DeleteThroughFilterAsync(s, id);

        Assert.Null(outcome.Error);
        Assert.True(outcome.EndpointReached);
        Assert.IsType<NoContentResult>(outcome.Result);
        Assert.Null(await s.FindByIdAsync(id));
    }

    // Turning Master mode off again blocks the next delete.
    [DatabaseFact]
    public async Task Delete_AfterMasterModeIsTurnedOffAgain_Returns403() {
        await using var s = await CategoryScope.CreateAsync();
        var first = await s.AddCategoryAsync(s.Name("First"));
        var second = await s.AddCategoryAsync(s.Name("Second"));

        await s.SetMasterModeAsync(true);
        Assert.Null((await DeleteThroughFilterAsync(s, first)).Error);
        await s.SetMasterModeAsync(false);
        var outcome = await DeleteThroughFilterAsync(s, second);

        Assert.Equal(403, Assert.IsType<ApiError>(outcome.Error).StatusCode);
        Assert.NotNull(await s.FindByIdAsync(second));
    }

    // DELETE: removing a category

    [DatabaseFact]
    public async Task Delete_UnusedCategory_RemovesOnlyThatCategory() {
        await using var s = await CategoryScope.CreateAsync();
        var gone = await s.AddCategoryAsync(s.Name("Gone"), "🌷");
        var kept = await s.AddCategoryAsync(s.Name("Kept"), "🎄");

        var result = await s.Controller().DeleteCategory(gone, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await s.FindByIdAsync(gone));
        Assert.NotNull(await s.FindByIdAsync(kept));
    }

    // No category has this id: 404, and nothing is written.
    [DatabaseFact]
    public async Task Delete_MissingCategory_Returns404() {
        await using var s = await CategoryScope.CreateAsync();

        var error = await DeleteFailsAsync(s, int.MaxValue);

        Assert.Equal(404, error.StatusCode);
        Assert.Equal(DoesNotExist, error.Message);
        Assert.Null(error.Code);
        Assert.Empty(await s.Db.RowsAsync());
    }

    // Deleting the same category twice: the second one is a 404.
    [DatabaseFact]
    public async Task Delete_SameCategoryTwice_SecondReturns404() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Once"));
        await s.Controller().DeleteCategory(id, CancellationToken.None);

        var error = await DeleteFailsAsync(s, id);

        Assert.Equal(404, error.StatusCode);
        Assert.Single(await s.Db.RowsAsync());
    }

    // The name can be used again once the category is gone.
    [DatabaseFact]
    public async Task Delete_ThenAddSameName_Works() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Reused");
        var id = await s.AddCategoryAsync(name);
        await s.Controller().DeleteCategory(id, CancellationToken.None);

        Created(await s.Controller().AddCategory(CategoryScope.NewRequest(name, null), CancellationToken.None));
    }

    // DELETE: the audit entry

    // One CATEGORY PERMANENTLY_DELETED entry with the category's name as the label and no details.
    [DatabaseFact]
    public async Task Delete_WritesOnePermanentlyDeletedEntry() {
        await using var s = await CategoryScope.CreateAsync();
        var name = s.Name("Audited");
        var id = await s.AddCategoryAsync(name, "🌷");
        await s.SetMasterModeAsync(true);

        await s.Controller().DeleteCategory(id, CancellationToken.None);

        var row = Assert.Single(await s.Db.RowsAsync());
        Assert.Equal("PERMANENTLY_DELETED", row.ActionType);
        Assert.Equal("CATEGORY", row.TargetType);
        Assert.Equal(id, row.TargetId);
        Assert.Equal(name, row.TargetLabel);
        Assert.Null(row.Details);
        Assert.Equal(s.Db.EmployeeId, row.EmployeeId);
        Assert.Equal(s.Db.DeviceId, row.DeviceId);
        Assert.True(row.IsElevated);
    }

    // DELETE: 409 while boxes use the category

    // An active box blocks the delete: 409 with the contract's sentence, and the box is listed in details.
    [DatabaseFact]
    public async Task Delete_CategoryWithAnActiveBox_Returns409WithTheBox() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("In use"));
        var box = await s.AddBoxAsync(id);

        var error = await DeleteFailsAsync(s, id);

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(BoxesStillUseIt, error.Message);
        Assert.Null(error.Code);
        Assert.Equal($$"""{"boxes":[{"id":{{box}},"isDeleted":false}]}""", DetailsJson(error));
    }

    // A soft-deleted box blocks it too, and is marked isDeleted: true.
    [DatabaseFact]
    public async Task Delete_CategoryWithOnlyASoftDeletedBox_Returns409MarkedDeleted() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Only deleted boxes"));
        var box = await s.AddBoxAsync(id, deleted: true);

        var error = await DeleteFailsAsync(s, id);

        Assert.Equal(409, error.StatusCode);
        Assert.Equal($$"""{"boxes":[{"id":{{box}},"isDeleted":true}]}""", DetailsJson(error));
    }

    // An unracked box still uses the category.
    [DatabaseFact]
    public async Task Delete_CategoryWithAnUnrackedBox_Returns409() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Unracked box"));
        var box = await s.AddBoxAsync(id, racked: false);

        var error = await DeleteFailsAsync(s, id);

        Assert.Equal(409, error.StatusCode);
        Assert.Equal($$"""{"boxes":[{"id":{{box}},"isDeleted":false}]}""", DetailsJson(error));
    }

    // Every box in the way is listed, active and soft-deleted together, sorted by box number.
    [DatabaseFact]
    public async Task Delete_ListsEveryBoxSortedByBoxNumber() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Many boxes"));
        var first = await s.AddBoxAsync(id, deleted: true);
        var second = await s.AddBoxAsync(id);
        var third = await s.AddBoxAsync(id, deleted: true);
        var fourth = await s.AddBoxAsync(id, racked: false);

        var error = await DeleteFailsAsync(s, id);

        using var details = JsonDocument.Parse(DetailsJson(error));
        var boxes = details.RootElement.GetProperty("boxes").EnumerateArray()
            .Select(b => (Id: b.GetProperty("id").GetInt32(), IsDeleted: b.GetProperty("isDeleted").GetBoolean()))
            .ToList();
        Assert.Equal(new[] { (first, true), (second, false), (third, true), (fourth, false) }, boxes);
        Assert.Equal(boxes.OrderBy(b => b.Id).ToList(), boxes);
    }

    // Boxes of another category are not listed, and do not block this one.
    [DatabaseFact]
    public async Task Delete_IgnoresBoxesOfOtherCategories() {
        await using var s = await CategoryScope.CreateAsync();
        var empty = await s.AddCategoryAsync(s.Name("Empty"));
        var busy = await s.AddCategoryAsync(s.Name("Busy"));
        await s.AddBoxAsync(busy);

        var result = await s.Controller().DeleteCategory(empty, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await s.FindByIdAsync(empty));
        Assert.NotNull(await s.FindByIdAsync(busy));
    }

    // The 409 changes nothing: the category and its boxes are still there, and no entry is written.
    [DatabaseFact]
    public async Task Delete_Refused_ChangesNothingAndWritesNoEntry() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Stays"), "🌷");
        await s.AddBoxAsync(id);
        await s.SetMasterModeAsync(true);

        await DeleteFailsAsync(s, id);

        var category = await s.FindByIdAsync(id);
        Assert.NotNull(category);
        Assert.Equal("🌷", category!.Symbol);
        Assert.Equal(1, await s.Db.ScalarAsync<int>("SELECT COUNT(*) FROM BOX WHERE category_id = @id", new { id }));
        Assert.Empty(await s.Db.RowsAsync());
    }

    // Once the last box is moved away or permanently deleted, the same delete works.
    [DatabaseFact]
    public async Task Delete_AfterTheLastBoxIsGone_Succeeds() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Freed"));
        var box = await s.AddBoxAsync(id);
        Assert.Equal(409, (await DeleteFailsAsync(s, id)).StatusCode);

        await s.DeleteBoxAsync(box);
        var result = await s.Controller().DeleteCategory(id, CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await s.FindByIdAsync(id));
    }

    // 409 is checked after the category is found, so a missing category is still a 404.
    [DatabaseFact]
    public async Task Delete_MissingCategoryIsA404NotA409() {
        await using var s = await CategoryScope.CreateAsync();
        var id = await s.AddCategoryAsync(s.Name("Removed first"));
        await s.Controller().DeleteCategory(id, CancellationToken.None);

        var error = await DeleteFailsAsync(s, id);

        Assert.Equal(404, error.StatusCode);
    }
}
