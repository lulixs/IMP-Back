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

// Tests for GET and PUT /api/settings (docs/api/settings.md), and the default tablet theme in GET /api/setup/status.
// The field rules need no database. The rest call the controller directly against the Docker database, and put the
// store's settings back afterward. [RequireMasterMode] is tested on its own in RequireMasterModeAttributeTests, and
// doesn't run when a controller is called directly.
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

    private static SettingsRequest Request(int? alert, int? idle, int? hours, int? days, string? theme = "rift") =>
        new() {
            AlertThresholdDays = alert, IdleTimeoutMinutes = idle, SessionTokenHours = hours, DeviceTokenDays = days,
            DefaultTabletTheme = theme,
        };

    private static T Value<T>(ActionResult<T> result) => (T)((OkObjectResult)result.Result!).Value!;

    // Field rules

    [Theory]
    [InlineData(null, 5, 12, 90, SettingsController.AlertThresholdError)]
    [InlineData(0, 5, 12, 90, SettingsController.AlertThresholdError)]
    [InlineData(366, 5, 12, 90, SettingsController.AlertThresholdError)]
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
    [InlineData(null)]
    [InlineData("")]
    [InlineData("dark")]
    public void Validate_RefusesAMissingOrUnknownDefaultTabletTheme(string? theme) {
        var error = Assert.Throws<ApiError>(() => SettingsController.Validate(Request(180, 5, 12, 90, theme)));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(SettingsController.DefaultTabletThemeError, error.Message);
    }

    [Theory]
    [InlineData("rift", "rift")]
    [InlineData("NORD", "nord")]
    [InlineData(" Core ", "core")]
    public void Validate_AcceptsEachThemeInAnyCase_AndAnswersInLowercase(string theme, string expected) {
        Assert.Equal(expected, SettingsController.Validate(Request(180, 5, 12, 90, theme)).DefaultTabletTheme);
    }

    [Theory]
    [InlineData(1, 1, 1, 1)]
    [InlineData(365, 60, 24, 365)]
    public void Validate_AcceptsTheEndsOfEachRange(int alert, int idle, int hours, int days) {
        var settings = SettingsController.Validate(Request(alert, idle, hours, days));

        Assert.Equal((alert, idle, hours, days),
            (settings.AlertThresholdDays, settings.IdleTimeoutMinutes, settings.SessionTokenHours, settings.DeviceTokenDays));
    }

    // Against the database

    private static Task<StoreSettings?> StoredAsync(TestDatabase db) => db.Connection.QuerySingleOrDefaultAsync<StoreSettings>("""
        SELECT alert_threshold_days, idle_timeout_minutes, session_token_hours, device_token_days,
               LOWER(default_tablet_theme) AS default_tablet_theme
        FROM MASTER_ACCOUNT WHERE id = 1
        """);

    private static Task RestoreAsync(TestDatabase db, StoreSettings s) => db.ExecuteAsync("""
        UPDATE MASTER_ACCOUNT SET alert_threshold_days = @AlertThresholdDays, idle_timeout_minutes = @IdleTimeoutMinutes,
            session_token_hours = @SessionTokenHours, device_token_days = @DeviceTokenDays,
            default_tablet_theme = UPPER(@DefaultTabletTheme) WHERE id = 1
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
            // Changes only idle sign-out, session length, and the default tablet theme. The box tests read the alert
            // threshold while they run, and the sign-in tests the device length, so those two stay as they are.
            var request = Request(before.AlertThresholdDays, before.IdleTimeoutMinutes == 7 ? 8 : 7,
                before.SessionTokenHours == 3 ? 4 : 3, before.DeviceTokenDays,
                before.DefaultTabletTheme == "nord" ? "core" : "nord");

            var saved = Value(await ControllerFor(db.EmployeeId, db.DeviceId).Save(request, CancellationToken.None));
            var after = (await StoredAsync(db))!;

            Assert.Equal(request.IdleTimeoutMinutes, after.IdleTimeoutMinutes);
            Assert.Equal(request.SessionTokenHours, after.SessionTokenHours);
            Assert.Equal(request.DefaultTabletTheme, after.DefaultTabletTheme);
            Assert.Equal(JsonSerializer.Serialize(after), JsonSerializer.Serialize(saved));

            var entry = Assert.Single(await db.RowsAsync(employeeId: db.EmployeeId));
            Assert.Equal(("EDITED", "MASTER", 1, "Master account", true),
                (entry.ActionType, entry.TargetType, entry.TargetId, entry.TargetLabel, entry.IsElevated));
            // Only the three changed fields are listed, the theme in lowercase.
            using var details = JsonDocument.Parse(entry.Details!);
            var changes = details.RootElement.GetProperty("changes").EnumerateArray().ToArray();
            Assert.Equal(new[] { "idleTimeoutMinutes", "sessionTokenHours", "defaultTabletTheme" },
                changes.Select(c => c.GetProperty("field").GetString()).ToArray());
            Assert.Equal((before.DefaultTabletTheme, request.DefaultTabletTheme),
                (changes[2].GetProperty("from").GetString(), changes[2].GetProperty("to").GetString()));
        } finally {
            await RestoreAsync(db, before);
        }
    }

    [DatabaseFact]
    public async Task Save_WithNothingChanged_WritesNoEntry() {
        await using var db = await TestDatabase.CreateAsync();
        var before = (await StoredAsync(db))!;
        var request = Request(before.AlertThresholdDays, before.IdleTimeoutMinutes, before.SessionTokenHours,
            before.DeviceTokenDays, before.DefaultTabletTheme.ToUpperInvariant());

        await ControllerFor(db.EmployeeId, db.DeviceId).Save(request, CancellationToken.None);

        Assert.Empty(await db.RowsAsync(employeeId: db.EmployeeId));
    }

    [DatabaseFact]
    public async Task SetupStatus_SendsTheStoredDefaultTabletTheme() {
        await using var db = await TestDatabase.CreateAsync();
        var before = (await StoredAsync(db))!;
        try {
            await RestoreAsync(db, new StoreSettings {
                AlertThresholdDays = before.AlertThresholdDays, IdleTimeoutMinutes = before.IdleTimeoutMinutes,
                SessionTokenHours = before.SessionTokenHours, DeviceTokenDays = before.DeviceTokenDays,
                DefaultTabletTheme = "nord",
            });
            var setup = new SetupController(new MySqlConnectionFactory(TestDatabase.ConnectionString), null!, null!);

            var reply = (OkObjectResult)await setup.GetStatus(CancellationToken.None);
            var status = JsonSerializer.Serialize(reply.Value);

            Assert.Equal("{\"isSetUp\":true,\"defaultTabletTheme\":\"nord\"}", status);
        } finally {
            await RestoreAsync(db, before);
        }
    }
}
