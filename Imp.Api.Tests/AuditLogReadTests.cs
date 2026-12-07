using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Imp.Api.Controllers;
using Imp.Api.Data;
using Imp.Api.Errors;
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

// GET /api/audit-log. Calls controller directly, against Docker database
public class AuditLogReadTests {

    // Calls GET and checks it answered with 200
    private static async Task<JsonElement> GetAsync(string? before = null, string? limit = null) {
        var controller = new AuditLogController( new MySqlConnectionFactory(TestDatabase.ConnectionString));
        var result = Assert.IsType<OkObjectResult>(await controller.Get(before, limit, CancellationToken.None));
        var json = JsonSerializer.Serialize(result.Value, JsonSerializerOptions.Web);
        return JsonDocument.Parse(json).RootElement;
    }

    // Who can call it
    [Fact]
    public void Get_NeedsMasterMode() {
        var get = typeof(AuditLogController).GetMethod(nameof(AuditLogController.Get))!;
        Assert.NotNull(get.GetCustomAttribute<RequireMasterModeAttribute>());
    }

    [Fact]
    public void Controller_NeedsASessionToken() {
        var authorize = typeof(AuditLogController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.Equal(AuthPolicies.Session, authorize!.Policy);
    }

    [Fact]
    public void Route_IsApiAuditLog() {
        var route = typeof(AuditLogController).GetCustomAttribute<RouteAttribute>();
        Assert.Equal("api/audit-log", route!.Template);
    }

    // Master Mode off and the endpoint never runs
    [DatabaseFact]
    public async Task Get_WithMasterModeOff_Returns403() {
        await using var db = await TestDatabase.CreateAsync();
        await db.ExecuteAsync("UPDATE DEVICE SET is_elevated = FALSE WHERE id = @deviceId", new { deviceId = db.DeviceId });

        // The attribute on method, removing it fails this test
        var attribute = typeof(AuditLogController)
            .GetMethod(nameof(AuditLogController.Get))!
            .GetCustomAttribute<RequireMasterModeAttribute>();
        Assert.NotNull(attribute);

        // A made-up request from this test's tablet, with a session token's claims
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] {
            new Claim(TokenClaims.Kind, TokenClaims.SessionKind),
            new Claim(TokenClaims.EmployeeId, db.EmployeeId.ToString()),
            new Claim(TokenClaims.DeviceId, db.DeviceId.ToString()),
        }, "test"));
        var services = new ServiceCollection()
            .AddSingleton<IDbConnectionFactory>(new MySqlConnectionFactory(TestDatabase.ConnectionString))
            .BuildServiceProvider();
        var http = new DefaultHttpContext { User = user, RequestServices = services };
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var executing = new ActionExecutingContext(
            actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());

        // Stands in for the endpoint. If the filter lets the request through, it calls this.
        var endpointReached = false;
        Task<ActionExecutedContext> Endpoint() {
            endpointReached = true;
            return Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), new object()));
        }

        var error = await Assert.ThrowsAsync<ApiError>(() => attribute!.OnActionExecutionAsync(executing, Endpoint));
        Assert.Equal(403, error.StatusCode);
        Assert.Equal("Turn on Master mode first.", error.Message);
        Assert.False(endpointReached);
    }

    [DatabaseFact]
    public async Task Get_ReturnsEntriesNewestFirst_InTheContractShape() {
        await using var db = await TestDatabase.CreateAsync();
        await db.BeginAsync();
        await db.WriteAsync(db.NewEntry());
        var edit = db.NewEntry();
        edit.ActionType = AuditAction.EDITED;
        edit.IsElevated = true;
        edit.Details = """{"changes":[{"field":"fullness","from":"HALF","to":"FULL"}]}""";
        await db.WriteAsync(edit);
        await db.CommitAsync();
        var newestId = await db.ScalarAsync<int>(
            "SELECT MAX(id) FROM AUDIT_LOG WHERE employee_id = @id", new { id = db.EmployeeId });

        var reply = await GetAsync(before: (newestId + 1).ToString(), limit: "200");

        // Other tests may be writing entries at the same time, so keep only this test's two
        var mine = reply.GetProperty("entries").EnumerateArray()
            .Where(e => e.GetProperty("employee").GetProperty("id").GetInt32() == db.EmployeeId)
            .ToList();
        Assert.Equal(2, mine.Count);

        var newest = mine[0];
        Assert.Equal(newestId, newest.GetProperty("id").GetInt32());
        Assert.Equal("EDITED", newest.GetProperty("action").GetString());
        Assert.Equal("BOX", newest.GetProperty("targetType").GetString());
        Assert.Equal(1234, newest.GetProperty("targetId").GetInt32());
        Assert.Equal("#1234", newest.GetProperty("targetLabel").GetString());
        Assert.True(newest.GetProperty("isElevated").GetBoolean());
        Assert.Equal(db.DeviceId, newest.GetProperty("device").GetProperty("id").GetInt32());
        Assert.EndsWith("Z", newest.GetProperty("timestamp").GetString());
        Assert.Equal("FULL", newest.GetProperty("details").GetProperty("changes")[0].GetProperty("to").GetString());

        var older = mine[1];
        Assert.Equal("ADDED", older.GetProperty("action").GetString());
        Assert.Equal(JsonValueKind.Null, older.GetProperty("details").ValueKind);
    }

    // Paging
    [DatabaseFact]
    public async Task NextPage_StartsBelowTheLastEntry_WithNoRepeats() {
        var page1 = await GetAsync(limit: "2");
        var page1Ids = page1.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetInt32()).ToList();
        var nextBefore = page1.GetProperty("nextBefore").GetInt32();
        Assert.Equal(2, page1Ids.Count);
        Assert.True(page1Ids[0] > page1Ids[1]);
        Assert.Equal(page1Ids[1], nextBefore);

        var page2 = await GetAsync(before: nextBefore.ToString(), limit: "2");
        var page2Ids = page2.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetInt32()).ToList();
        Assert.NotEmpty(page2Ids);
        Assert.All(page2Ids, id => Assert.True(id < nextBefore));
    }

    [DatabaseFact]
    public async Task LastPage_ExactlyFull_HasNoNextBefore() {
        // Exactly 'limit' entries are left (only the oldest), so the extra row never comes back
        await using var db = await TestDatabase.CreateAsync();
        var oldestId = await db.ScalarAsync<int>("SELECT MIN(id) FROM AUDIT_LOG");

        var reply = await GetAsync(before: (oldestId + 1).ToString(), limit: "1");

        var entry = Assert.Single(reply.GetProperty("entries").EnumerateArray());
        Assert.Equal(oldestId, entry.GetProperty("id").GetInt32());
        Assert.Equal(JsonValueKind.Null, reply.GetProperty("nextBefore").ValueKind);
    }

    [DatabaseFact]
    public async Task BeforeTheOldest_IsAnEmptyPage() {
        await using var db = await TestDatabase.CreateAsync();
        var oldestId = await db.ScalarAsync<int>("SELECT MIN(id) FROM AUDIT_LOG");

        var reply = await GetAsync(before: oldestId.ToString());

        Assert.Empty(reply.GetProperty("entries").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, reply.GetProperty("nextBefore").ValueKind);
    }

    // Bad values
    [Theory]
    [InlineData("0")]
    [InlineData("201")]
    [InlineData("-5")]
    [InlineData("abc")]
    [InlineData("1.5")]
    public async Task BadLimit_Is400(string limit) {
        var error = await Assert.ThrowsAsync<ApiError>(() => GetAsync(limit: limit));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal("Limit must be a number from 1 to 200.", error.Message);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("12.5")]
    public async Task BadBefore_Is400(string before) {
        var error = await Assert.ThrowsAsync<ApiError>(() => GetAsync(before: before));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal("Before must be a number.", error.Message);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("200")]
    public async Task EdgeLimits_AreAllowed(string limit) {
        await GetAsync(limit: limit);
    }
}