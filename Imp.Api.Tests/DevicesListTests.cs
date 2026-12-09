using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Imp.Api.Controllers;
using Imp.Api.Data;
using Imp.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Imp.Api.Tests;

// GET /api/devices (docs/api/devices.md), the Signed-in Devices list. Calls the controller directly with a session
// token's claims, against the Docker database. The 403 itself is tested in RequireMasterModeAttributeTests.
public class DevicesListTests {
    // GetAll never hashes or makes tokens, but the controller's constructor asks for both.
    private const string Secret = "test-only-secret-that-is-long-enough-for-hs256";

    // A controller that sees the request as coming from this employee, signed in on this tablet.
    private static DevicesController ControllerFor(int employeeId, int deviceId) {
        var identity = new ClaimsIdentity(new[] {
            new Claim(TokenClaims.Kind, TokenClaims.SessionKind),
            new Claim(TokenClaims.EmployeeId, employeeId.ToString()),
            new Claim(TokenClaims.DeviceId, deviceId.ToString()),
        }, "test");
        return new DevicesController(
            new MySqlConnectionFactory(TestDatabase.ConnectionString), new BcryptPasswordHasher(), new TokenService(Secret)) {
            ControllerContext = new ControllerContext {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
            }
        };
    }

    // Calls GET as this test's tablet and returns the reply as JSON, the way the app sees it.
    private static async Task<JsonElement> GetAsync(TestDatabase db) {
        var result = Assert.IsType<OkObjectResult>(
            await ControllerFor(db.EmployeeId, db.DeviceId).GetAll(CancellationToken.None));
        var json = JsonSerializer.Serialize(result.Value, JsonSerializerOptions.Web);
        return JsonDocument.Parse(json).RootElement;
    }

    // Other tests and the sample data add tablets too, so keep only the ones this test made, in the order sent.
    private static List<JsonElement> Only(JsonElement reply, params int[] ids) =>
        reply.GetProperty("devices").EnumerateArray().Where(d => ids.Contains(d.GetProperty("id").GetInt32())).ToList();

    // Who can call it

    [Fact]
    public void GetAll_NeedsASessionTokenAndMasterMode() {
        var get = typeof(DevicesController).GetMethod(nameof(DevicesController.GetAll))!;
        Assert.Equal(AuthPolicies.Session, get.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.NotNull(get.GetCustomAttribute<RequireMasterModeAttribute>());
    }

    // Tablet setup and renew take no session token, so [Authorize] on the class would lock a new tablet out.
    [Fact]
    public void Controller_HasNoAuthorizeOnTheClass() {
        Assert.Null(typeof(DevicesController).GetCustomAttribute<AuthorizeAttribute>());
        Assert.Null(typeof(DevicesController).GetCustomAttribute<RequireMasterModeAttribute>());
    }

    // The reply

    [DatabaseFact]
    public async Task GetAll_GivesEachTabletInTheContractShape() {
        await using var db = await TestDatabase.CreateAsync();
        // This tablet: the test's employee is signed in, in Master mode.
        await db.ExecuteAsync(
            "UPDATE DEVICE SET active_employee_id = @employeeId, is_elevated = TRUE, " +
            "last_activity_at = '2026-11-19 19:44:00' WHERE id = @deviceId",
            new { employeeId = db.EmployeeId, deviceId = db.DeviceId });
        // Another tablet with no one signed in.
        var idle = await db.CreateDeviceAsync();

        var mine = Only(await GetAsync(db), db.DeviceId, idle);
        Assert.Equal(2, mine.Count);
        var thisTablet = mine.Single(d => d.GetProperty("id").GetInt32() == db.DeviceId);
        var other = mine.Single(d => d.GetProperty("id").GetInt32() == idle);

        Assert.StartsWith("test-device-", thisTablet.GetProperty("name").GetString());
        Assert.True(thisTablet.GetProperty("isThisTablet").GetBoolean());
        Assert.Equal(db.EmployeeId, thisTablet.GetProperty("activeEmployee").GetProperty("id").GetInt32());
        Assert.StartsWith("test-employee-", thisTablet.GetProperty("activeEmployee").GetProperty("name").GetString());
        Assert.True(thisTablet.GetProperty("isElevated").GetBoolean());
        // Stored as UTC, sent with the Z the contract asks for.
        Assert.Equal("2026-11-19T19:44:00Z", thisTablet.GetProperty("lastActivityAt").GetString());

        Assert.False(other.GetProperty("isThisTablet").GetBoolean());
        Assert.Equal(JsonValueKind.Null, other.GetProperty("activeEmployee").ValueKind);
        Assert.False(other.GetProperty("isElevated").GetBoolean());
    }

    [DatabaseFact]
    public async Task GetAll_LeavesOutRemovedTablets() {
        await using var db = await TestDatabase.CreateAsync();
        var removed = await db.CreateDeviceAsync();
        await db.ExecuteAsync("UPDATE DEVICE SET removed_at = UTC_TIMESTAMP() WHERE id = @removed", new { removed });

        var mine = Only(await GetAsync(db), db.DeviceId, removed);
        Assert.Equal(db.DeviceId, Assert.Single(mine).GetProperty("id").GetInt32());
    }

    // The contract says isElevated is always false with no one signed in, even if a row says otherwise.
    [DatabaseFact]
    public async Task GetAll_NeverSaysMasterOnWithNoOneSignedIn() {
        await using var db = await TestDatabase.CreateAsync();
        var halfUpdated = await db.CreateDeviceAsync();
        await db.ExecuteAsync("UPDATE DEVICE SET is_elevated = TRUE WHERE id = @halfUpdated", new { halfUpdated });

        var tablet = Assert.Single(Only(await GetAsync(db), halfUpdated));
        Assert.False(tablet.GetProperty("isElevated").GetBoolean());
    }

    // Sorted by name ignoring capitals: a, B, c. A sort that minded capitals would give B, a, c.
    [DatabaseFact]
    public async Task GetAll_SortsByNameIgnoringCapitals() {
        await using var db = await TestDatabase.CreateAsync();
        var prefix = "test-device-" + Guid.NewGuid().ToString("N") + "-";
        var c = db.DeviceId;
        var a = await db.CreateDeviceAsync();
        var b = await db.CreateDeviceAsync();
        await db.ExecuteAsync("UPDATE DEVICE SET device_name = @name WHERE id = @id", new { name = prefix + "c", id = c });
        await db.ExecuteAsync("UPDATE DEVICE SET device_name = @name WHERE id = @id", new { name = prefix + "a", id = a });
        await db.ExecuteAsync("UPDATE DEVICE SET device_name = @name WHERE id = @id", new { name = prefix + "B", id = b });

        var order = Only(await GetAsync(db), a, b, c).Select(d => d.GetProperty("id").GetInt32()).ToList();
        Assert.Equal(new[] { a, b, c }, order);
    }
}
