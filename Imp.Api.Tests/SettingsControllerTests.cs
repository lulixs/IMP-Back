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

// Tests for GET and PUT /api/settings (docs/api/settings.md). The field rules need no database. The rest call the
// controller directly against the Docker database, and put the store's settings back afterward. [RequireMasterMode]
// is tested on its own in RequireMasterModeAttributeTests, and doesn't run when a controller is called directly.
public class SettingsControllerTests {
    private static SettingsController ControllerFor(int employeeId, int deviceId) {
        var identity = new ClaimsIdentity(new[] {
            new Claim(TokenClaims.Kind, TokenClaims.SessionKind),
            new Claim(TokenClaims.EmployeeId, employeeId.ToString()),
            new Claim(TokenClaims.DeviceId, deviceId.ToString()),
        }, "test");
        return new SettingsController(new MySqlConnectionFactory(TestDatabase.ConnectionString)) {
            ControllerContext = new ControllerContext {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
            }
        };
    }

    private static SettingsRequest Request(int? alert, int? idle, int? hours, int? days) => new() {
        AlertThresholdDays = alert, IdleTimeoutMinutes = idle, SessionTokenHours = hours, DeviceTokenDays = days,
    };

    private static T Value<T>(ActionResult<T> result) => (T)((OkObjectResult)result.Result!).Value!;

    // Field rules

    [Theory]
    [InlineData(null, 5, 12, 90, SettingsController.AlertThresholdError)]
    [InlineData(0, 5, 12, 90, SettingsController.AlertThresholdError)]
    [InlineData(3651, 5, 12, 90, SettingsController.AlertThresholdError)]
    [InlineData(180, null, 12, 90, SettingsController.IdleTimeoutError)]
    [InlineData(180, 0, 12, 90, SettingsController.IdleTimeoutError)]
    [InlineData(180, 61, 12, 90, SettingsController.IdleTimeoutError)]
    [InlineData(180, 5, null, 90, SettingsController.SessionHoursError)]
    [InlineData(180, 5, 0, 90, SettingsController.SessionHoursError)]
    [InlineData(180, 5, 25, 90, SettingsController.SessionHoursError)]
    [InlineData(180, 5, 12, null, SettingsController.DeviceDaysError)]
    [InlineData(180, 5, 12, 0, SettingsController.DeviceDaysError)]
    [InlineData(180, 5, 12, 366, SettingsController.DeviceDaysError)]
    // Two bad fields: the first in the contract's order is the one sent.
    [InlineData(0, 0, 12, 90, SettingsController.AlertThresholdError)]
    public void Validate_RefusesValuesOutsideTheLimits(int? alert, int? idle, int? hours, int? days, string message) {
        var error = Assert.Throws<ApiError>(() => SettingsController.Validate(Request(alert, idle, hours, days)));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(message, error.Message);
    }

    [Theory]
    [InlineData(1, 1, 1, 1)]
    [InlineData(3650, 60, 24, 365)]
    public void Validate_AcceptsTheEndsOfEachRange(int alert, int idle, int hours, int days) {
        var settings = SettingsController.Validate(Request(alert, idle, hours, days));

        Assert.Equal((alert, idle, hours, days),
            (settings.AlertThresholdDays, settings.IdleTimeoutMinutes, settings.SessionTokenHours, settings.DeviceTokenDays));
    }

    // Against the database

    private static Task<StoreSettings?> StoredAsync(TestDatabase db) => db.Connection.QuerySingleOrDefaultAsync<StoreSettings>("""
        SELECT alert_threshold_days, idle_timeout_minutes, session_token_hours, device_token_days
        FROM MASTER_ACCOUNT WHERE id = 1
        """);

    private static Task RestoreAsync(TestDatabase db, StoreSettings s) => db.ExecuteAsync("""
        UPDATE MASTER_ACCOUNT SET alert_threshold_days = @AlertThresholdDays, idle_timeout_minutes = @IdleTimeoutMinutes,
            session_token_hours = @SessionTokenHours, device_token_days = @DeviceTokenDays WHERE id = 1
        """, s);

    [DatabaseFact]
    public async Task Get_ReturnsTheStoredSettings() {
        await using var db = await TestDatabase.CreateAsync();
        var stored = await StoredAsync(db);
        Assert.True(stored is not null, "These tests need a Master account. Reset the database to load the sample data.");

        var settings = Value(await ControllerFor(db.EmployeeId, db.DeviceId).Get(CancellationToken.None));

        Assert.Equal(JsonSerializer.Serialize(stored), JsonSerializer.Serialize(settings));
    }

    [DatabaseFact]
    public async Task Save_StoresTheValuesAndWritesOneMasterEditedEntry() {
        await using var db = await TestDatabase.CreateAsync();
        var before = (await StoredAsync(db))!;
        try {
            // Changes only idle sign-out and session length. The box tests read the alert threshold while they run,
            // and the sign-in tests the device length, so those two stay as they are.
            var request = Request(before.AlertThresholdDays, before.IdleTimeoutMinutes == 7 ? 8 : 7,
                before.SessionTokenHours == 3 ? 4 : 3, before.DeviceTokenDays);

            var saved = Value(await ControllerFor(db.EmployeeId, db.DeviceId).Save(request, CancellationToken.None));
            var after = (await StoredAsync(db))!;

            Assert.Equal(request.IdleTimeoutMinutes, after.IdleTimeoutMinutes);
            Assert.Equal(request.SessionTokenHours, after.SessionTokenHours);
            Assert.Equal(JsonSerializer.Serialize(after), JsonSerializer.Serialize(saved));

            var entry = Assert.Single(await db.RowsAsync(employeeId: db.EmployeeId));
            Assert.Equal(("EDITED", "MASTER", 1, "Master account", true),
                (entry.ActionType, entry.TargetType, entry.TargetId, entry.TargetLabel, entry.IsElevated));
            // Only the two changed fields are listed.
            using var details = JsonDocument.Parse(entry.Details!);
            var fields = details.RootElement.GetProperty("changes").EnumerateArray()
                .Select(c => c.GetProperty("field").GetString()).ToArray();
            Assert.Equal(new[] { "idleTimeoutMinutes", "sessionTokenHours" }, fields);
        } finally {
            await RestoreAsync(db, before);
        }
    }

    [DatabaseFact]
    public async Task Save_WithNothingChanged_WritesNoEntry() {
        await using var db = await TestDatabase.CreateAsync();
        var before = (await StoredAsync(db))!;
        var request = Request(before.AlertThresholdDays, before.IdleTimeoutMinutes, before.SessionTokenHours,
            before.DeviceTokenDays);

        await ControllerFor(db.EmployeeId, db.DeviceId).Save(request, CancellationToken.None);

        Assert.Empty(await db.RowsAsync(employeeId: db.EmployeeId));
    }
}
