using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Imp.Api.Controllers;
using Imp.Api.Data;
using Imp.Api.Errors;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Imp.Api.Tests;

// Tests for the Master only employee endpoints (docs/api/accounts.md): list, add, edit, deactivate, reactivate.
// The three things that matter most are signing the employee out of every tablet, the 409 for deactivating
// your own account, and the 403 with Master mode off. The rest covers the name and PIN rules, the 409 for a
// taken name, and the audit entries, including that nothing is written when nothing changed.
//
// They call the controller directly with a session token's claims, against the Docker database. If the database
// is not running they are skipped, like the other database tests. GET /api/employees/active is not covered here.
//
// Every employee these tests create has a random name starting with the same prefix, so EmployeeScope can
// remove them at the end. The error JSON (status, sentence) is written by the exception handler in Program.cs,
// which these tests do not run. They check the ApiError the controller throws.
public class EmployeesWriteTests {
    private const string EnterAName = "Enter an employee name of 1 to 100 characters.";
    private const string EnterAPin = "Enter a 6-digit PIN.";
    private const string NameTaken = "An employee with this name already exists. Choose another name.";
    private const string DoesNotExist = "This employee doesn't exist.";
    private const string OwnAccount = "You can't deactivate the account you're signed in with.";
    private const string TurnOnMasterModeFirst = "Turn on Master mode first.";

    // Setup

    // A fast stand-in for bcrypt, so most tests don't wait for cost 12. One test uses the real one.
    private sealed class FakeHasher : IPasswordHasher {
        public string Hash(string pin) => "hash:" + pin;
        public bool Verify(string pin, string storedHash) => storedHash == "hash:" + pin;
    }

    private sealed class EmployeeRow {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public bool IsActivated { get; set; }
        public string PinHash { get; set; } = "";
    }

    // Everything one test needs: its own employee and tablet (from TestDatabase) who is making the requests,
    // a controller that sees the request as coming from them, helpers to make other employees and tablets,
    // and cleanup of all of it.
    private sealed class EmployeeScope : IAsyncDisposable {
        public TestDatabase Db { get; private set; } = null!;
        // Starts every employee name this test makes. Letters first, so it is a valid name.
        public string Prefix { get; } = "te" + Guid.NewGuid().ToString("N")[..16];

        private readonly List<int> _deviceIds = new();

        public static async Task<EmployeeScope> CreateAsync() {
            var scope = new EmployeeScope { Db = await TestDatabase.CreateAsync() };
            // The tablet has the test's employee signed in, as it would for any request with a session token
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

        public EmployeesController Controller(IPasswordHasher? hasher = null) =>
            new(new MySqlConnectionFactory(TestDatabase.ConnectionString), hasher ?? new FakeHasher()) {
                ControllerContext = new ControllerContext {
                    HttpContext = new DefaultHttpContext { User = Principal() }
                }
            };

        // Builds the request the way the app sends it, so this works whether the request is a class or a record
        public static NewEmployeeRequest NewRequest(string? name, string? pin) =>
            JsonSerializer.Deserialize<NewEmployeeRequest>(
                JsonSerializer.Serialize(new { name, pin }), JsonSerializerOptions.Web)!;

        public static EditEmployeeRequest EditRequest(string? name, string? pin = null) =>
            JsonSerializer.Deserialize<EditEmployeeRequest>(
                JsonSerializer.Serialize(new { name, pin }), JsonSerializerOptions.Web)!;

        public Task SetMasterModeAsync(bool on) =>
            Db.ExecuteAsync("UPDATE DEVICE SET is_elevated = @on WHERE id = @deviceId",
                new { on, deviceId = Db.DeviceId });

        // An employee added straight into the database, as if they had been there already
        public Task<int> AddEmployeeAsync(string name, bool activated = true, string pinHash = "hash:111111",
                DateTime? lastSignInAt = null) =>
            Db.ScalarAsync<int>(
                """
                INSERT INTO EMPLOYEE_ACCOUNT (name, pin_hash, is_activated, last_sign_in_at)
                VALUES (@name, @pinHash, @activated, @lastSignInAt);
                SELECT LAST_INSERT_ID();
                """,
                new { name, pinHash, activated, lastSignInAt });

        // Another tablet, with this employee signed in on it (or nobody)
        public async Task<int> AddTabletAsync(int? employeeId, bool masterMode = false) {
            var id = await Db.ScalarAsync<int>(
                """
                INSERT INTO DEVICE (device_name, active_employee_id, is_elevated)
                VALUES (@name, @employeeId, @masterMode);
                SELECT LAST_INSERT_ID();
                """,
                new { name = "test-device-" + Guid.NewGuid().ToString("N"), employeeId, masterMode });
            _deviceIds.Add(id);
            return id;
        }

        public Task<int?> SignedInOnAsync(int tabletId) =>
            Db.ScalarAsync<int?>("SELECT active_employee_id FROM DEVICE WHERE id = @tabletId", new { tabletId });

        public Task<bool> MasterModeOnAsync(int tabletId) =>
            Db.ScalarAsync<bool>("SELECT is_elevated FROM DEVICE WHERE id = @tabletId", new { tabletId });

        public Task<EmployeeRow?> FindAsync(int id) => FindWhereAsync("id = @id", new { id });

        public Task<EmployeeRow?> FindByNameAsync(string name) => FindWhereAsync("name = @name", new { name });

        private async Task<EmployeeRow?> FindWhereAsync(string where, object parameters) {
            var rows = await Dapper.SqlMapper.QueryAsync<EmployeeRow>(
                Db.Connection,
                $"SELECT id AS Id, name AS Name, is_activated AS IsActivated, pin_hash AS PinHash FROM EMPLOYEE_ACCOUNT WHERE {where}",
                parameters);
            return rows.SingleOrDefault();
        }

        // How many employees this test's names have made. Only these are counted, because other tests
        // add and remove employees at the same time.
        public Task<int> CountMineAsync() =>
            Db.ScalarAsync<int>("SELECT COUNT(*) FROM EMPLOYEE_ACCOUNT WHERE name LIKE @like", new { like = Prefix + "%" });

        public async ValueTask DisposeAsync() {
            try {
                // Tablets point at employees, so they go first
                if (_deviceIds.Count > 0)
                    await Db.ExecuteAsync("DELETE FROM DEVICE WHERE id IN @ids", new { ids = _deviceIds.ToArray() });
                // Find this test's employees with a plain read, then change and delete them by id. A DELETE or UPDATE
                // ... WHERE name LIKE locks every employee row it looks at, which can catch another test's employee
                // while that test adds a box, and MySQL then stops one of them as a deadlock (as in CategoriesWriteTests).
                var employeeIds = (await Dapper.SqlMapper.QueryAsync<int>(
                    Db.Connection, "SELECT id FROM EMPLOYEE_ACCOUNT WHERE name LIKE @like", new { like = Prefix + "%" })).ToArray();
                if (employeeIds.Length > 0) {
                    await Db.ExecuteAsync(
                        "UPDATE DEVICE SET active_employee_id = NULL WHERE active_employee_id IN @ids", new { ids = employeeIds });
                    await Db.ExecuteAsync("DELETE FROM EMPLOYEE_ACCOUNT WHERE id IN @ids", new { ids = employeeIds });
                }
            } catch {
                // Best effort. Names are random, so a leftover never collides with another test.
            }
            await Db.DisposeAsync();
        }
    }

    // What the endpoints return on success
    private static EmployeeRecord OkEmployee(IActionResult result) {
        var ok = Assert.IsType<OkObjectResult>(result);
        return Assert.IsType<EmployeeRecord>(ok.Value);
    }

    private static EmployeeRecord CreatedEmployee(IActionResult result) {
        var created = Assert.IsType<ObjectResult>(result);
        Assert.Equal(201, created.StatusCode);
        return Assert.IsType<EmployeeRecord>(created.Value);
    }

    private static Task<ApiError> AddFailsAsync(EmployeeScope s, string? name, string? pin = "123456") =>
        Assert.ThrowsAsync<ApiError>(() =>
            s.Controller().AddEmployee(EmployeeScope.NewRequest(name, pin), CancellationToken.None));

    private static Task<ApiError> EditFailsAsync(EmployeeScope s, int id, string? name, string? pin = null) =>
        Assert.ThrowsAsync<ApiError>(() =>
            s.Controller().EditEmployee(id, EmployeeScope.EditRequest(name, pin), CancellationToken.None));

    private static Task<ApiError> DeactivateFailsAsync(EmployeeScope s, int id) =>
        Assert.ThrowsAsync<ApiError>(() => s.Controller().Deactivate(id, CancellationToken.None));

    private static Task<ApiError> ReactivateFailsAsync(EmployeeScope s, int id) =>
        Assert.ThrowsAsync<ApiError>(() => s.Controller().Reactivate(id, CancellationToken.None));

    // The "changes" list of an audit entry's details
    private static JsonElement ChangesOf(AuditRow row) {
        Assert.NotNull(row.Details);
        using var doc = JsonDocument.Parse(row.Details!);
        return doc.RootElement.GetProperty("changes").Clone();
    }

    // What the filter and the endpoint did for one request
    private sealed class FilterOutcome {
        public bool EndpointReached { get; set; }
        public Exception? Error { get; set; }
        public IActionResult? Result { get; set; }
    }

    // The five Master only endpoints, by method name, each with a valid request for the given employee
    private static Func<EmployeesController, Task<IActionResult>> Call(EmployeeScope s, string method, int id) =>
        method switch {
            nameof(EmployeesController.GetAll) =>
                c => c.GetAll(CancellationToken.None),
            nameof(EmployeesController.AddEmployee) =>
                c => c.AddEmployee(EmployeeScope.NewRequest(s.Name("New"), "123456"), CancellationToken.None),
            nameof(EmployeesController.EditEmployee) =>
                c => c.EditEmployee(id, EmployeeScope.EditRequest(s.Name("Renamed")), CancellationToken.None),
            nameof(EmployeesController.Deactivate) =>
                c => c.Deactivate(id, CancellationToken.None),
            nameof(EmployeesController.Reactivate) =>
                c => c.Reactivate(id, CancellationToken.None),
            _ => throw new ArgumentException("Not a Master only endpoint: " + method),
        };

    // Sends a request through the [RequireMasterMode] filter that is actually on the method, then into the
    // real endpoint if the filter lets it through.
    private static async Task<FilterOutcome> ThroughFilterAsync(EmployeeScope s, string method,
            Func<EmployeesController, Task<IActionResult>> endpoint) {
        var attribute = typeof(EmployeesController).GetMethod(method)!.GetCustomAttribute<RequireMasterModeAttribute>();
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
            outcome.Result = await endpoint(controller);
            return new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), controller);
        }

        try {
            await attribute!.OnActionExecutionAsync(executing, Endpoint);
        } catch (Exception ex) {
            outcome.Error = ex;
        }
        return outcome;
    }

    private static readonly string[] MasterOnlyMethods = {
        nameof(EmployeesController.GetAll),
        nameof(EmployeesController.AddEmployee),
        nameof(EmployeesController.EditEmployee),
        nameof(EmployeesController.Deactivate),
        nameof(EmployeesController.Reactivate),
    };

    // GET: the list

    // Every employee comes back, deactivated ones too, sorted by name ignoring capital letters.
    [DatabaseFact]
    public async Task GetAll_ListsEveryEmployeeSortedByName() {
        await using var s = await EmployeeScope.CreateAsync();
        await s.AddEmployeeAsync(s.Name("b second"));
        await s.AddEmployeeAsync(s.Name("C third"), activated: false);
        await s.AddEmployeeAsync(s.Name("a first"));

        var ok = Assert.IsType<OkObjectResult>(await s.Controller().GetAll(CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value, JsonSerializerOptions.Web));
        var mine = json.RootElement.GetProperty("employees").EnumerateArray()
            .Where(e => e.GetProperty("name").GetString()!.StartsWith(s.Prefix))
            .ToList();

        Assert.Equal(new[] { s.Name("a first"), s.Name("b second"), s.Name("C third") },
            mine.Select(e => e.GetProperty("name").GetString()).ToArray());
        Assert.Equal(new[] { true, true, false }, mine.Select(e => e.GetProperty("isActivated").GetBoolean()).ToArray());
    }

    // Each employee has id, name, isActivated and lastSignInAt, and nothing about the PIN.
    [DatabaseFact]
    public async Task GetAll_EmployeeHasOnlyTheFourFields() {
        await using var s = await EmployeeScope.CreateAsync();
        await s.AddEmployeeAsync(s.Name("Fields"));

        var ok = Assert.IsType<OkObjectResult>(await s.Controller().GetAll(CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value, JsonSerializerOptions.Web));
        var mine = json.RootElement.GetProperty("employees").EnumerateArray()
            .Single(e => e.GetProperty("name").GetString() == s.Name("Fields"));

        Assert.Equal(new[] { "id", "isActivated", "lastSignInAt", "name" },
            mine.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray());
    }

    // lastSignInAt is UTC text ending in Z, or null for someone who never signed in.
    [DatabaseFact]
    public async Task GetAll_LastSignInIsUtcWithZ_OrNull() {
        await using var s = await EmployeeScope.CreateAsync();
        await s.AddEmployeeAsync(s.Name("a Signed in"), lastSignInAt: new DateTime(2026, 11, 17, 13, 2, 0));
        await s.AddEmployeeAsync(s.Name("b Never"));

        var ok = Assert.IsType<OkObjectResult>(await s.Controller().GetAll(CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value, JsonSerializerOptions.Web));
        var mine = json.RootElement.GetProperty("employees").EnumerateArray()
            .Where(e => e.GetProperty("name").GetString()!.StartsWith(s.Prefix))
            .ToList();

        Assert.Equal("2026-11-17T13:02:00Z", mine[0].GetProperty("lastSignInAt").GetString());
        Assert.Equal(JsonValueKind.Null, mine[1].GetProperty("lastSignInAt").ValueKind);
    }

    // POST: adding an employee

    // A valid name and PIN: 201 with the new employee, activated and never signed in, and the row is saved.
    [DatabaseFact]
    public async Task Add_Returns201WithAnActivatedEmployeeWhoNeverSignedIn() {
        await using var s = await EmployeeScope.CreateAsync();
        var name = s.Name("Candy");

        var employee = CreatedEmployee(await s.Controller()
            .AddEmployee(EmployeeScope.NewRequest(name, "482913"), CancellationToken.None));

        Assert.True(employee.Id > 0);
        Assert.Equal(name, employee.Name);
        Assert.True(employee.IsActivated);
        Assert.Null(employee.LastSignInAt);
        var row = await s.FindAsync(employee.Id);
        Assert.NotNull(row);
        Assert.Equal(name, row!.Name);
        Assert.True(row.IsActivated);
    }

    // The reply never has the PIN or its hash.
    [DatabaseFact]
    public async Task Add_ResponseHasNoPin() {
        await using var s = await EmployeeScope.CreateAsync();

        var employee = CreatedEmployee(await s.Controller()
            .AddEmployee(EmployeeScope.NewRequest(s.Name("NoPin"), "482913"), CancellationToken.None));

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(employee, JsonSerializerOptions.Web));
        Assert.Equal(new[] { "id", "isActivated", "lastSignInAt", "name" },
            json.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToArray());
    }

    // The PIN is saved as a hash the hasher made, never as typed.
    [DatabaseFact]
    public async Task Add_SavesTheHashNotThePin() {
        await using var s = await EmployeeScope.CreateAsync();
        var name = s.Name("Hashed");

        CreatedEmployee(await s.Controller()
            .AddEmployee(EmployeeScope.NewRequest(name, "482913"), CancellationToken.None));

        var row = await s.FindByNameAsync(name);
        Assert.Equal("hash:482913", row!.PinHash);
        Assert.NotEqual("482913", row.PinHash);
    }

    // With the real hasher the saved value is a bcrypt hash at cost 12 (D-162), and it checks out against the PIN.
    [DatabaseFact]
    public async Task Add_WithTheRealHasher_SavesBcryptAtCost12() {
        await using var s = await EmployeeScope.CreateAsync();
        var name = s.Name("Bcrypt");

        CreatedEmployee(await s.Controller(new BcryptPasswordHasher())
            .AddEmployee(EmployeeScope.NewRequest(name, "482913"), CancellationToken.None));

        var hash = (await s.FindByNameAsync(name))!.PinHash;
        Assert.StartsWith("$2", hash);
        Assert.Contains("$12$", hash);
        Assert.True(new BcryptPasswordHasher().Verify("482913", hash));
        Assert.False(new BcryptPasswordHasher().Verify("482914", hash));
    }

    // A PIN is a string, so a leading zero is kept.
    [DatabaseFact]
    public async Task Add_PinWithALeadingZero_IsKept() {
        await using var s = await EmployeeScope.CreateAsync();
        var name = s.Name("Zero");

        CreatedEmployee(await s.Controller()
            .AddEmployee(EmployeeScope.NewRequest(name, "012345"), CancellationToken.None));

        Assert.Equal("hash:012345", (await s.FindByNameAsync(name))!.PinHash);
    }

    // Spaces around the name are removed before it is saved.
    [DatabaseFact]
    public async Task Add_TrimsTheName() {
        await using var s = await EmployeeScope.CreateAsync();
        var name = s.Name("Trimmed");

        var employee = CreatedEmployee(await s.Controller()
            .AddEmployee(EmployeeScope.NewRequest("   " + name + "  ", "123456"), CancellationToken.None));

        Assert.Equal(name, employee.Name);
        Assert.NotNull(await s.FindByNameAsync(name));
    }

    // The longest name is 100 characters, and spaces do not count toward it.
    [DatabaseFact]
    public async Task Add_NameOf100Characters_IsAccepted() {
        await using var s = await EmployeeScope.CreateAsync();
        var name = s.Name(length: 100);
        Assert.Equal(100, name.Length);

        var employee = CreatedEmployee(await s.Controller()
            .AddEmployee(EmployeeScope.NewRequest("  " + name + "  ", "123456"), CancellationToken.None));

        Assert.Equal(name, employee.Name);
    }

    // 101 characters is a 400, and nothing is saved.
    [DatabaseFact]
    public async Task Add_NameOf101Characters_Returns400() {
        await using var s = await EmployeeScope.CreateAsync();

        var error = await AddFailsAsync(s, s.Name(length: 101));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(EnterAName, error.Message);
        Assert.Equal(0, await s.CountMineAsync());
    }

    // No name, or only spaces: 400 and nothing is saved.
    [DatabaseTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Add_MissingOrBlankName_Returns400(string? name) {
        await using var s = await EmployeeScope.CreateAsync();

        var error = await AddFailsAsync(s, name);

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(EnterAName, error.Message);
    }

    // A PIN that is not exactly 6 digits is a 400, whatever else is wrong with it, and nothing is saved.
    [DatabaseTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345a")]
    [InlineData("12 456")]
    [InlineData(" 123456")]
    [InlineData("123456 ")]
    [InlineData("123456\n")]
    [InlineData("١٢٣٤٥٦")]
    public async Task Add_BadPin_Returns400(string? pin) {
        await using var s = await EmployeeScope.CreateAsync();

        var error = await AddFailsAsync(s, s.Name("Bad pin"), pin);

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(EnterAPin, error.Message);
        Assert.Equal(0, await s.CountMineAsync());
    }

    // A taken name is a 409, the same in other capital letters and with spaces around it. Nothing is added.
    [DatabaseTheory]
    [InlineData("same")]
    [InlineData("lower")]
    [InlineData("upper")]
    [InlineData("spaces")]
    public async Task Add_NameTaken_Returns409(string how) {
        await using var s = await EmployeeScope.CreateAsync();
        var name = s.Name("Grace Kim");
        await s.AddEmployeeAsync(name);
        var tried = how switch {
            "lower" => name.ToLowerInvariant(),
            "upper" => name.ToUpperInvariant(),
            "spaces" => "  " + name + "  ",
            _ => name,
        };

        var error = await AddFailsAsync(s, tried);

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(NameTaken, error.Message);
        Assert.Equal(1, await s.CountMineAsync());
        Assert.Empty(await s.Db.RowsAsync());
    }

    // A deactivated employee keeps their name, so it can't be used again.
    [DatabaseFact]
    public async Task Add_NameOfADeactivatedEmployee_Returns409() {
        await using var s = await EmployeeScope.CreateAsync();
        var name = s.Name("Gone");
        await s.AddEmployeeAsync(name, activated: false);

        var error = await AddFailsAsync(s, name);

        Assert.Equal(409, error.StatusCode);
    }

    // A name that only starts the same way, or contains the other one, is a different name.
    [DatabaseFact]
    public async Task Add_NameThatOnlyOverlaps_IsAccepted() {
        await using var s = await EmployeeScope.CreateAsync();
        await s.AddEmployeeAsync(s.Name("Sam"));

        CreatedEmployee(await s.Controller()
            .AddEmployee(EmployeeScope.NewRequest(s.Name("Samantha"), "123456"), CancellationToken.None));

        Assert.Equal(2, await s.CountMineAsync());
    }

    // Adding writes one EMPLOYEE ADDED entry: the new name as the label, the new id as the target, null details.
    [DatabaseFact]
    public async Task Add_WritesOneEmployeeAddedEntry() {
        await using var s = await EmployeeScope.CreateAsync();
        var name = s.Name("Audited");

        var employee = CreatedEmployee(await s.Controller()
            .AddEmployee(EmployeeScope.NewRequest(name, "123456"), CancellationToken.None));

        var entry = Assert.Single(await s.Db.RowsAsync());
        Assert.Equal("ADDED", entry.ActionType);
        Assert.Equal("EMPLOYEE", entry.TargetType);
        Assert.Equal(employee.Id, entry.TargetId);
        Assert.Equal(name, entry.TargetLabel);
        Assert.Equal(s.Db.EmployeeId, entry.EmployeeId);
        Assert.Equal(s.Db.DeviceId, entry.DeviceId);
        Assert.Null(entry.Details);
    }

    // The entry records that Master mode was on for the tablet that made the request.
    [DatabaseFact]
    public async Task Add_WithMasterModeOn_RecordsItInTheEntry() {
        await using var s = await EmployeeScope.CreateAsync();
        await s.SetMasterModeAsync(true);

        CreatedEmployee(await s.Controller()
            .AddEmployee(EmployeeScope.NewRequest(s.Name("Elevated"), "123456"), CancellationToken.None));

        Assert.True(Assert.Single(await s.Db.RowsAsync()).IsElevated);
    }

    // A request that is refused writes nothing at all.
    [DatabaseFact]
    public async Task Add_Refused_WritesNoEntry() {
        await using var s = await EmployeeScope.CreateAsync();

        await AddFailsAsync(s, s.Name("Refused"), "12345");

        Assert.Empty(await s.Db.RowsAsync());
    }

    // PUT: editing an employee

    // A new name only: 200 with the saved employee. The PIN and the sign-in stay as they were.
    [DatabaseFact]
    public async Task Edit_NameOnly_SavesTheNameAndKeepsThePin() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Candy"), pinHash: "hash:111111", lastSignInAt: new DateTime(2026, 11, 17, 13, 2, 0));

        var employee = OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Candace")), CancellationToken.None));

        Assert.Equal(id, employee.Id);
        Assert.Equal(s.Name("Candace"), employee.Name);
        Assert.True(employee.IsActivated);
        Assert.Equal(new DateTime(2026, 11, 17, 13, 2, 0, DateTimeKind.Utc), employee.LastSignInAt);
        var row = await s.FindAsync(id);
        Assert.Equal(s.Name("Candace"), row!.Name);
        Assert.Equal("hash:111111", row.PinHash);
    }

    // A new PIN only: the hash changes and the name stays.
    [DatabaseFact]
    public async Task Edit_PinOnly_SavesTheNewHash() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Pin change"), pinHash: "hash:111111");

        OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Pin change"), "654321"), CancellationToken.None));

        var row = await s.FindAsync(id);
        Assert.Equal("hash:654321", row!.PinHash);
        Assert.Equal(s.Name("Pin change"), row.Name);
    }

    // The new PIN follows the same rule as adding.
    [DatabaseTheory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12345a")]
    [InlineData(" 123456")]
    public async Task Edit_BadPin_Returns400AndChangesNothing(string pin) {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Keeps pin"), pinHash: "hash:111111");
        var tablet = await s.AddTabletAsync(id);

        var error = await EditFailsAsync(s, id, s.Name("Renamed"), pin);

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(EnterAPin, error.Message);
        var row = await s.FindAsync(id);
        Assert.Equal(s.Name("Keeps pin"), row!.Name);
        Assert.Equal("hash:111111", row.PinHash);
        Assert.Equal(id, await s.SignedInOnAsync(tablet));
        Assert.Empty(await s.Db.RowsAsync());
    }

    // The name is required, even when only the PIN changes.
    [DatabaseTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Edit_MissingOrBlankName_Returns400(string? name) {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Named"));

        var error = await EditFailsAsync(s, id, name, "654321");

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(EnterAName, error.Message);
        Assert.Equal(s.Name("Named"), (await s.FindAsync(id))!.Name);
    }

    [DatabaseFact]
    public async Task Edit_NameOf101Characters_Returns400() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Short"));

        var error = await EditFailsAsync(s, id, s.Name(length: 101));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(EnterAName, error.Message);
    }

    // A name another employee has is a 409, in any capital letters. A deactivated employee's name counts too.
    [DatabaseTheory]
    [InlineData("same", true)]
    [InlineData("upper", true)]
    [InlineData("same", false)]
    public async Task Edit_NameOfAnotherEmployee_Returns409(string how, bool otherIsActivated) {
        await using var s = await EmployeeScope.CreateAsync();
        var other = s.Name("Other person");
        await s.AddEmployeeAsync(other, activated: otherIsActivated);
        var id = await s.AddEmployeeAsync(s.Name("Me"));
        var tried = how == "upper" ? other.ToUpperInvariant() : other;

        var error = await EditFailsAsync(s, id, tried, "654321");

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(NameTaken, error.Message);
        var row = await s.FindAsync(id);
        Assert.Equal(s.Name("Me"), row!.Name);
        Assert.Equal("hash:111111", row.PinHash);
        Assert.Empty(await s.Db.RowsAsync());
    }

    // Changing only the capital letters of your own name is allowed, and it counts as a change.
    [DatabaseFact]
    public async Task Edit_OnlyCapitalLetters_IsSavedAndAudited() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("grace kim"));

        var employee = OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Grace Kim")), CancellationToken.None));

        Assert.Equal(s.Name("Grace Kim"), employee.Name);
        Assert.Equal(s.Name("Grace Kim"), (await s.FindAsync(id))!.Name);
        Assert.Single(await s.Db.RowsAsync());
    }

    // No employee with the id: 404, and nothing is written.
    [DatabaseFact]
    public async Task Edit_MissingEmployee_Returns404() {
        await using var s = await EmployeeScope.CreateAsync();

        var error = await EditFailsAsync(s, 2_000_000_000, s.Name("Nobody"), "654321");

        Assert.Equal(404, error.StatusCode);
        Assert.Equal(DoesNotExist, error.Message);
        Assert.Empty(await s.Db.RowsAsync());
    }

    // A deactivated employee can be edited, and stays deactivated.
    [DatabaseFact]
    public async Task Edit_DeactivatedEmployee_IsSavedAndStaysDeactivated() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Away"), activated: false);

        var employee = OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Away again")), CancellationToken.None));

        Assert.False(employee.IsActivated);
        Assert.False((await s.FindAsync(id))!.IsActivated);
        Assert.Equal(s.Name("Away again"), (await s.FindAsync(id))!.Name);
    }

    // Same name and no PIN: the employee comes back as they were, nothing is saved, and no entry is written.
    [DatabaseFact]
    public async Task Edit_NothingChanged_WritesNoEntry() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Same"), pinHash: "hash:111111");

        var employee = OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Same")), CancellationToken.None));

        Assert.Equal(s.Name("Same"), employee.Name);
        Assert.Empty(await s.Db.RowsAsync());
        Assert.Equal("hash:111111", (await s.FindAsync(id))!.PinHash);
    }

    // Spaces around an unchanged name are trimmed first, so it still counts as unchanged.
    [DatabaseFact]
    public async Task Edit_SameNameWithSpaces_WritesNoEntry() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Padded"));

        OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest("  " + s.Name("Padded") + "  "), CancellationToken.None));

        Assert.Empty(await s.Db.RowsAsync());
    }

    // Nothing changed also signs nobody out.
    [DatabaseFact]
    public async Task Edit_NothingChanged_SignsNobodyOut() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Stays"));
        var tablet = await s.AddTabletAsync(id, masterMode: true);

        OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Stays")), CancellationToken.None));

        Assert.Equal(id, await s.SignedInOnAsync(tablet));
        Assert.True(await s.MasterModeOnAsync(tablet));
    }

    // Edit: audit entries

    // A name change: one EDITED entry with the new name as the label and one change with from and to.
    [DatabaseFact]
    public async Task Edit_NameChange_WritesEditedEntryWithFromAndTo() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Candy"));

        OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Candace")), CancellationToken.None));

        var entry = Assert.Single(await s.Db.RowsAsync());
        Assert.Equal("EDITED", entry.ActionType);
        Assert.Equal("EMPLOYEE", entry.TargetType);
        Assert.Equal(id, entry.TargetId);
        Assert.Equal(s.Name("Candace"), entry.TargetLabel);
        var change = Assert.Single(ChangesOf(entry).EnumerateArray());
        Assert.Equal("name", change.GetProperty("field").GetString());
        Assert.Equal(s.Name("Candy"), change.GetProperty("from").GetString());
        Assert.Equal(s.Name("Candace"), change.GetProperty("to").GetString());
        Assert.False(change.TryGetProperty("note", out _));
    }

    // A PIN change is recorded with a note and no values (D-197), so the PIN can't be found in the log.
    [DatabaseFact]
    public async Task Edit_PinChange_IsRecordedWithANoteAndNoValues() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Pin note"));

        OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Pin note"), "654321"), CancellationToken.None));

        var entry = Assert.Single(await s.Db.RowsAsync());
        Assert.Equal("EDITED", entry.ActionType);
        var change = Assert.Single(ChangesOf(entry).EnumerateArray());
        Assert.Equal("pin", change.GetProperty("field").GetString());
        Assert.Equal("PIN changed", change.GetProperty("note").GetString());
        Assert.False(change.TryGetProperty("from", out _));
        Assert.False(change.TryGetProperty("to", out _));
        Assert.DoesNotContain("654321", entry.Details);
        Assert.DoesNotContain("hash", entry.Details!);
    }

    // Both at once: still one entry, listing the name first and then the PIN.
    [DatabaseFact]
    public async Task Edit_NameAndPin_WritesOneEntryWithTwoChanges() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Both"));

        OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Both renamed"), "654321"), CancellationToken.None));

        var entry = Assert.Single(await s.Db.RowsAsync());
        var changes = ChangesOf(entry).EnumerateArray().ToList();
        Assert.Equal(new[] { "name", "pin" }, changes.Select(c => c.GetProperty("field").GetString()).ToArray());
        Assert.Equal(s.Name("Both renamed"), entry.TargetLabel);
    }

    // Edit: signing out

    // A new PIN signs the employee out of every tablet, and Master mode on those tablets turns off (D-206).
    [DatabaseFact]
    public async Task Edit_NewPin_SignsTheEmployeeOutOfEveryTablet() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Everywhere"));
        var one = await s.AddTabletAsync(id);
        var two = await s.AddTabletAsync(id, masterMode: true);
        var three = await s.AddTabletAsync(id);

        OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Everywhere"), "654321"), CancellationToken.None));

        foreach (var tablet in new[] { one, two, three }) {
            Assert.Null(await s.SignedInOnAsync(tablet));
            Assert.False(await s.MasterModeOnAsync(tablet));
        }
    }

    // Other employees stay signed in, on other tablets and on the tablet that made the request.
    [DatabaseFact]
    public async Task Edit_NewPin_LeavesOtherEmployeesSignedIn() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Target"));
        var bystander = await s.AddEmployeeAsync(s.Name("Bystander"));
        await s.AddTabletAsync(id);
        var bystanderTablet = await s.AddTabletAsync(bystander, masterMode: true);
        await s.SetMasterModeAsync(true);

        OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Target"), "654321"), CancellationToken.None));

        Assert.Equal(bystander, await s.SignedInOnAsync(bystanderTablet));
        Assert.True(await s.MasterModeOnAsync(bystanderTablet));
        Assert.Equal(s.Db.EmployeeId, await s.SignedInOnAsync(s.Db.DeviceId));
        Assert.True(await s.MasterModeOnAsync(s.Db.DeviceId));
    }

    // A new name alone signs nobody out, and neither does a null PIN.
    [DatabaseFact]
    public async Task Edit_NameOnly_KeepsTheEmployeeSignedIn() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Rename only"));
        var tablet = await s.AddTabletAsync(id, masterMode: true);

        OkEmployee(await s.Controller()
            .EditEmployee(id, EmployeeScope.EditRequest(s.Name("Renamed only"), null), CancellationToken.None));

        Assert.Equal(id, await s.SignedInOnAsync(tablet));
        Assert.True(await s.MasterModeOnAsync(tablet));
    }

    // Changing your own PIN signs you out here too. The request itself still succeeds.
    [DatabaseFact]
    public async Task Edit_OwnPin_SignsThisTabletOutAndStillReturns200() {
        await using var s = await EmployeeScope.CreateAsync();
        var me = s.Db.EmployeeId;
        var name = (await s.Db.ScalarAsync<string>("SELECT name FROM EMPLOYEE_ACCOUNT WHERE id = @me", new { me }))!;

        var employee = OkEmployee(await s.Controller()
            .EditEmployee(me, EmployeeScope.EditRequest(name, "654321"), CancellationToken.None));

        Assert.Equal(me, employee.Id);
        Assert.Null(await s.SignedInOnAsync(s.Db.DeviceId));
    }

    // POST: deactivating

    // 200 with isActivated false, and the row is deactivated. The name and last sign-in stay.
    [DatabaseFact]
    public async Task Deactivate_Returns200WithIsActivatedFalse() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Leaving"), lastSignInAt: new DateTime(2026, 11, 17, 13, 2, 0));

        var employee = OkEmployee(await s.Controller().Deactivate(id, CancellationToken.None));

        Assert.Equal(id, employee.Id);
        Assert.Equal(s.Name("Leaving"), employee.Name);
        Assert.False(employee.IsActivated);
        Assert.NotNull(employee.LastSignInAt);
        Assert.False((await s.FindAsync(id))!.IsActivated);
    }

    // The sign-out: every tablet that names the employee forgets them and turns Master mode off.
    [DatabaseFact]
    public async Task Deactivate_SignsTheEmployeeOutOfEveryTablet() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("On three tablets"));
        var one = await s.AddTabletAsync(id);
        var two = await s.AddTabletAsync(id, masterMode: true);
        var three = await s.AddTabletAsync(id);

        OkEmployee(await s.Controller().Deactivate(id, CancellationToken.None));

        foreach (var tablet in new[] { one, two, three }) {
            Assert.Null(await s.SignedInOnAsync(tablet));
            Assert.False(await s.MasterModeOnAsync(tablet));
        }
    }

    // Only that employee is signed out: other tablets, and the tablet making the request, are not touched.
    [DatabaseFact]
    public async Task Deactivate_LeavesEveryoneElseSignedIn() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Target"));
        var bystander = await s.AddEmployeeAsync(s.Name("Bystander"));
        await s.AddTabletAsync(id);
        var bystanderTablet = await s.AddTabletAsync(bystander, masterMode: true);
        var emptyTablet = await s.AddTabletAsync(null);
        await s.SetMasterModeAsync(true);

        OkEmployee(await s.Controller().Deactivate(id, CancellationToken.None));

        Assert.Equal(bystander, await s.SignedInOnAsync(bystanderTablet));
        Assert.True(await s.MasterModeOnAsync(bystanderTablet));
        Assert.Null(await s.SignedInOnAsync(emptyTablet));
        Assert.Equal(s.Db.EmployeeId, await s.SignedInOnAsync(s.Db.DeviceId));
        Assert.True(await s.MasterModeOnAsync(s.Db.DeviceId));
    }

    // After deactivating, no tablet names the employee, which is what makes their session tokens stop working.
    [DatabaseFact]
    public async Task Deactivate_LeavesNoTabletNamingTheEmployee() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Gone everywhere"));
        await s.AddTabletAsync(id);
        await s.AddTabletAsync(id);

        OkEmployee(await s.Controller().Deactivate(id, CancellationToken.None));

        Assert.Equal(0, await s.Db.ScalarAsync<int>(
            "SELECT COUNT(*) FROM DEVICE WHERE active_employee_id = @id", new { id }));
    }

    // An employee who is not signed in anywhere is deactivated all the same.
    [DatabaseFact]
    public async Task Deactivate_EmployeeNotSignedInAnywhere_Works() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Nowhere"));

        var employee = OkEmployee(await s.Controller().Deactivate(id, CancellationToken.None));

        Assert.False(employee.IsActivated);
    }

    // One EMPLOYEE DEACTIVATED entry with the employee's name as the label and null details.
    [DatabaseFact]
    public async Task Deactivate_WritesOneEmployeeDeactivatedEntry() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Audited"));

        OkEmployee(await s.Controller().Deactivate(id, CancellationToken.None));

        var entry = Assert.Single(await s.Db.RowsAsync());
        Assert.Equal("DEACTIVATED", entry.ActionType);
        Assert.Equal("EMPLOYEE", entry.TargetType);
        Assert.Equal(id, entry.TargetId);
        Assert.Equal(s.Name("Audited"), entry.TargetLabel);
        Assert.Equal(s.Db.EmployeeId, entry.EmployeeId);
        Assert.Equal(s.Db.DeviceId, entry.DeviceId);
        Assert.Null(entry.Details);
    }

    // Already deactivated: the employee comes back as they are and no second entry is written.
    [DatabaseFact]
    public async Task Deactivate_AlreadyDeactivated_WritesNoEntry() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Twice"), activated: false);

        var employee = OkEmployee(await s.Controller().Deactivate(id, CancellationToken.None));

        Assert.False(employee.IsActivated);
        Assert.Empty(await s.Db.RowsAsync());
    }

    [DatabaseFact]
    public async Task Deactivate_TwiceInARow_WritesOnlyOneEntry() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Double tap"));

        OkEmployee(await s.Controller().Deactivate(id, CancellationToken.None));
        OkEmployee(await s.Controller().Deactivate(id, CancellationToken.None));

        Assert.Single(await s.Db.RowsAsync());
    }

    [DatabaseFact]
    public async Task Deactivate_MissingEmployee_Returns404() {
        await using var s = await EmployeeScope.CreateAsync();

        var error = await DeactivateFailsAsync(s, 2_000_000_000);

        Assert.Equal(404, error.StatusCode);
        Assert.Equal(DoesNotExist, error.Message);
        Assert.Empty(await s.Db.RowsAsync());
    }

    // The 409: the employee signed in on this tablet can't deactivate their own account.

    [DatabaseFact]
    public async Task Deactivate_OwnAccount_Returns409() {
        await using var s = await EmployeeScope.CreateAsync();

        var error = await DeactivateFailsAsync(s, s.Db.EmployeeId);

        Assert.Equal(409, error.StatusCode);
        Assert.Equal(OwnAccount, error.Message);
        Assert.Null(error.Code);
    }

    // The 409 changes nothing: still activated, still signed in with Master mode on, and no entry.
    [DatabaseFact]
    public async Task Deactivate_OwnAccount_ChangesNothing() {
        await using var s = await EmployeeScope.CreateAsync();
        await s.SetMasterModeAsync(true);
        var other = await s.AddTabletAsync(s.Db.EmployeeId);

        await DeactivateFailsAsync(s, s.Db.EmployeeId);

        Assert.True((await s.FindAsync(s.Db.EmployeeId))!.IsActivated);
        Assert.Equal(s.Db.EmployeeId, await s.SignedInOnAsync(s.Db.DeviceId));
        Assert.True(await s.MasterModeOnAsync(s.Db.DeviceId));
        // Their other tablet is not signed out either
        Assert.Equal(s.Db.EmployeeId, await s.SignedInOnAsync(other));
        Assert.Empty(await s.Db.RowsAsync());
    }

    // Someone else, even an employee signed in on another tablet right now, can be deactivated.
    [DatabaseFact]
    public async Task Deactivate_AnotherEmployeeSignedInElsewhere_Works() {
        await using var s = await EmployeeScope.CreateAsync();
        var other = await s.AddEmployeeAsync(s.Name("Colleague"));
        await s.AddTabletAsync(other);

        var employee = OkEmployee(await s.Controller().Deactivate(other, CancellationToken.None));

        Assert.False(employee.IsActivated);
    }

    // The same rule is there in both directions: the one who is blocked is only the requester.
    [DatabaseFact]
    public async Task Deactivate_OwnAccountIs409_ButEditingItIsNot() {
        await using var s = await EmployeeScope.CreateAsync();
        var name = (await s.Db.ScalarAsync<string>(
            "SELECT name FROM EMPLOYEE_ACCOUNT WHERE id = @id", new { id = s.Db.EmployeeId }))!;

        await DeactivateFailsAsync(s, s.Db.EmployeeId);
        var edited = OkEmployee(await s.Controller()
            .EditEmployee(s.Db.EmployeeId, EmployeeScope.EditRequest(name), CancellationToken.None));

        Assert.True(edited.IsActivated);
    }

    // POST: reactivating

    // 200 with isActivated true. The old PIN still works, because the hash is not touched.
    [DatabaseFact]
    public async Task Reactivate_Returns200AndKeepsTheOldPin() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Back"), activated: false, pinHash: "hash:111111");

        var employee = OkEmployee(await s.Controller().Reactivate(id, CancellationToken.None));

        Assert.True(employee.IsActivated);
        var row = await s.FindAsync(id);
        Assert.True(row!.IsActivated);
        Assert.Equal("hash:111111", row.PinHash);
    }

    // Reactivating does not sign anyone in. The employee does that with their PIN.
    [DatabaseFact]
    public async Task Reactivate_SignsNobodyIn() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Not signed in"), activated: false);
        var tablet = await s.AddTabletAsync(null);

        OkEmployee(await s.Controller().Reactivate(id, CancellationToken.None));

        Assert.Null(await s.SignedInOnAsync(tablet));
    }

    [DatabaseFact]
    public async Task Reactivate_WritesOneEmployeeActivatedEntry() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Welcome back"), activated: false);

        OkEmployee(await s.Controller().Reactivate(id, CancellationToken.None));

        var entry = Assert.Single(await s.Db.RowsAsync());
        Assert.Equal("ACTIVATED", entry.ActionType);
        Assert.Equal("EMPLOYEE", entry.TargetType);
        Assert.Equal(id, entry.TargetId);
        Assert.Equal(s.Name("Welcome back"), entry.TargetLabel);
        Assert.Null(entry.Details);
    }

    // Already activated: the employee comes back as they are and no entry is written.
    [DatabaseFact]
    public async Task Reactivate_AlreadyActivated_WritesNoEntry() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Never left"));

        var employee = OkEmployee(await s.Controller().Reactivate(id, CancellationToken.None));

        Assert.True(employee.IsActivated);
        Assert.Empty(await s.Db.RowsAsync());
    }

    [DatabaseFact]
    public async Task Reactivate_MissingEmployee_Returns404() {
        await using var s = await EmployeeScope.CreateAsync();

        var error = await ReactivateFailsAsync(s, 2_000_000_000);

        Assert.Equal(404, error.StatusCode);
        Assert.Equal(DoesNotExist, error.Message);
    }

    // Deactivate then reactivate: two entries in order, and the employee is not signed in anywhere afterwards.
    [DatabaseFact]
    public async Task DeactivateThenReactivate_WritesBothEntriesInOrder() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Round trip"));
        var tablet = await s.AddTabletAsync(id);

        OkEmployee(await s.Controller().Deactivate(id, CancellationToken.None));
        OkEmployee(await s.Controller().Reactivate(id, CancellationToken.None));

        var rows = await s.Db.RowsAsync();
        Assert.Equal(new[] { "DEACTIVATED", "ACTIVATED" }, rows.Select(r => r.ActionType).ToArray());
        Assert.Null(await s.SignedInOnAsync(tablet));
    }

    // Master mode: 403

    // Every Master only endpoint has [RequireMasterMode] and takes the session token.
    [Fact]
    public void EveryMasterOnlyEndpoint_HasTheFilterAndTheSessionPolicy() {
        foreach (var name in MasterOnlyMethods) {
            var method = typeof(EmployeesController).GetMethod(name)!;
            Assert.NotNull(method.GetCustomAttribute<RequireMasterModeAttribute>());
            Assert.Equal(AuthPolicies.Session, method.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        }
    }

    // The sign-in list is not Master only. It takes the device token, before anyone has signed in.
    [Fact]
    public void GetActive_IsNotMasterOnlyAndTakesTheDeviceToken() {
        var method = typeof(EmployeesController).GetMethod(nameof(EmployeesController.GetActive))!;
        Assert.Null(method.GetCustomAttribute<RequireMasterModeAttribute>());
        Assert.Equal(AuthPolicies.Device, method.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        // A policy on the class would be added to every method's own, so there must be none
        Assert.Null(typeof(EmployeesController).GetCustomAttribute<AuthorizeAttribute>());
        Assert.Null(typeof(EmployeesController).GetCustomAttribute<RequireMasterModeAttribute>());
    }

    // Master mode off: 403 "Turn on Master mode first." for each endpoint, and the endpoint never runs.
    [DatabaseTheory]
    [InlineData(nameof(EmployeesController.GetAll))]
    [InlineData(nameof(EmployeesController.AddEmployee))]
    [InlineData(nameof(EmployeesController.EditEmployee))]
    [InlineData(nameof(EmployeesController.Deactivate))]
    [InlineData(nameof(EmployeesController.Reactivate))]
    public async Task MasterModeOff_Returns403AndNeverReachesTheEndpoint(string method) {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Protected"));
        await s.SetMasterModeAsync(false);

        var outcome = await ThroughFilterAsync(s, method, Call(s, method, id));

        var error = Assert.IsType<ApiError>(outcome.Error);
        Assert.Equal(403, error.StatusCode);
        Assert.Equal(TurnOnMasterModeFirst, error.Message);
        Assert.Null(error.Code);
        Assert.False(outcome.EndpointReached);
    }

    // And nothing changed: the employee is as they were, no one was added, and no entry was written.
    [DatabaseTheory]
    [InlineData(nameof(EmployeesController.AddEmployee))]
    [InlineData(nameof(EmployeesController.EditEmployee))]
    [InlineData(nameof(EmployeesController.Deactivate))]
    [InlineData(nameof(EmployeesController.Reactivate))]
    public async Task MasterModeOff_ChangesNothing(string method) {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Untouched"), activated: method != nameof(EmployeesController.Reactivate),
            pinHash: "hash:111111");
        var tablet = await s.AddTabletAsync(id);
        await s.SetMasterModeAsync(false);

        await ThroughFilterAsync(s, method, Call(s, method, id));

        var row = await s.FindAsync(id);
        Assert.Equal(s.Name("Untouched"), row!.Name);
        Assert.Equal(method != nameof(EmployeesController.Reactivate), row.IsActivated);
        Assert.Equal("hash:111111", row.PinHash);
        Assert.Equal(1, await s.CountMineAsync());
        Assert.Equal(id, await s.SignedInOnAsync(tablet));
        Assert.Empty(await s.Db.RowsAsync());
    }

    // With Master mode off the answer is 403 even for an employee who does not exist, so it says nothing
    // about who exists.
    [DatabaseTheory]
    [InlineData(nameof(EmployeesController.EditEmployee))]
    [InlineData(nameof(EmployeesController.Deactivate))]
    [InlineData(nameof(EmployeesController.Reactivate))]
    public async Task MasterModeOff_Returns403EvenForAMissingEmployee(string method) {
        await using var s = await EmployeeScope.CreateAsync();
        await s.SetMasterModeAsync(false);

        var outcome = await ThroughFilterAsync(s, method, Call(s, method, 2_000_000_000));

        Assert.Equal(403, Assert.IsType<ApiError>(outcome.Error).StatusCode);
    }

    // The 403 comes before the 409: your own account with Master mode off is refused for Master mode first.
    [DatabaseFact]
    public async Task MasterModeOff_DeactivatingOwnAccount_Returns403NotTheConflict() {
        await using var s = await EmployeeScope.CreateAsync();
        await s.SetMasterModeAsync(false);

        var outcome = await ThroughFilterAsync(s, nameof(EmployeesController.Deactivate),
            c => c.Deactivate(s.Db.EmployeeId, CancellationToken.None));

        Assert.Equal(403, Assert.IsType<ApiError>(outcome.Error).StatusCode);
        Assert.False(outcome.EndpointReached);
    }

    // And before the 400: a bad request with Master mode off is a 403, not a complaint about the fields.
    [DatabaseFact]
    public async Task MasterModeOff_BadRequest_Returns403NotTheValidationError() {
        await using var s = await EmployeeScope.CreateAsync();
        await s.SetMasterModeAsync(false);

        var outcome = await ThroughFilterAsync(s, nameof(EmployeesController.AddEmployee),
            c => c.AddEmployee(EmployeeScope.NewRequest("", "1"), CancellationToken.None));

        Assert.Equal(403, Assert.IsType<ApiError>(outcome.Error).StatusCode);
    }

    // A tablet that has never turned Master mode on is refused the same way.
    [DatabaseFact]
    public async Task NeverTurnedMasterModeOn_Returns403() {
        await using var s = await EmployeeScope.CreateAsync();
        Assert.False(await s.MasterModeOnAsync(s.Db.DeviceId));

        var outcome = await ThroughFilterAsync(s, nameof(EmployeesController.GetAll),
            c => c.GetAll(CancellationToken.None));

        Assert.Equal(403, Assert.IsType<ApiError>(outcome.Error).StatusCode);
    }

    // Master mode on: the request gets through the filter and the endpoint runs.
    [DatabaseTheory]
    [InlineData(nameof(EmployeesController.GetAll))]
    [InlineData(nameof(EmployeesController.AddEmployee))]
    [InlineData(nameof(EmployeesController.EditEmployee))]
    [InlineData(nameof(EmployeesController.Deactivate))]
    [InlineData(nameof(EmployeesController.Reactivate))]
    public async Task MasterModeOn_ReachesTheEndpoint(string method) {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Reachable"));
        await s.SetMasterModeAsync(true);

        var outcome = await ThroughFilterAsync(s, method, Call(s, method, id));

        Assert.Null(outcome.Error);
        Assert.True(outcome.EndpointReached);
        Assert.NotNull(outcome.Result);
    }

    // Turning Master mode off again blocks the next request.
    [DatabaseFact]
    public async Task MasterModeTurnedOffAgain_Returns403() {
        await using var s = await EmployeeScope.CreateAsync();
        var id = await s.AddEmployeeAsync(s.Name("Twice"));
        await s.SetMasterModeAsync(true);
        Assert.Null((await ThroughFilterAsync(s, nameof(EmployeesController.Deactivate),
            c => c.Deactivate(id, CancellationToken.None))).Error);
        await s.SetMasterModeAsync(false);

        var outcome = await ThroughFilterAsync(s, nameof(EmployeesController.Reactivate),
            c => c.Reactivate(id, CancellationToken.None));

        Assert.Equal(403, Assert.IsType<ApiError>(outcome.Error).StatusCode);
        Assert.False((await s.FindAsync(id))!.IsActivated);
    }
}
