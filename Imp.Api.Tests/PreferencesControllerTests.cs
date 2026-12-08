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

// Tests for GET and PUT /api/preferences (docs/api/preferences.md). The value rules need no database. The rest use
// the test's own employee from TestDatabase, so the sample data is never changed.
public class PreferencesControllerTests {
    private static PreferencesController ControllerFor(int employeeId, int deviceId) {
        var identity = new ClaimsIdentity(new[] {
            new Claim(TokenClaims.Kind, TokenClaims.SessionKind),
            new Claim(TokenClaims.EmployeeId, employeeId.ToString()),
            new Claim(TokenClaims.DeviceId, deviceId.ToString()),
        }, "test");
        return new PreferencesController(new MySqlConnectionFactory(TestDatabase.ConnectionString)) {
            ControllerContext = new ControllerContext {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
            }
        };
    }

    private static Preferences Value(ActionResult<Preferences> result) => (Preferences)((OkObjectResult)result.Result!).Value!;

    [Theory]
    [InlineData(null, "short", PreferencesController.ThemeError)]
    [InlineData("pink", "short", PreferencesController.ThemeError)]
    [InlineData("core", null, PreferencesController.BoxNumberFormatError)]
    [InlineData("core", "long", PreferencesController.BoxNumberFormatError)]
    public void Validate_RefusesUnknownValues(string? theme, string? format, string message) {
        var error = Assert.Throws<ApiError>(() =>
            PreferencesController.Validate(new PreferencesRequest { Theme = theme, BoxNumberFormat = format }));

        Assert.Equal(400, error.StatusCode);
        Assert.Equal(message, error.Message);
    }

    [Fact]
    public void Validate_AcceptsAnyLetterCaseAndAnswersInLowercase() {
        var preferences = PreferencesController.Validate(new PreferencesRequest { Theme = "RIFT", BoxNumberFormat = "Padded" });

        Assert.Equal(new Preferences("rift", "padded"), preferences);
    }

    [DatabaseFact]
    public async Task Get_ANewEmployeeHasTheDefaults() {
        await using var db = await TestDatabase.CreateAsync();

        var preferences = Value(await ControllerFor(db.EmployeeId, db.DeviceId).Get(CancellationToken.None));

        Assert.Equal(new Preferences("rift", "short"), preferences);
    }

    [DatabaseFact]
    public async Task Save_StoresTheChoicesOnTheEmployeeOnlyAndWritesNoAuditEntry() {
        await using var db = await TestDatabase.CreateAsync();
        var other = await db.CreateEmployeeAsync();
        var controller = ControllerFor(db.EmployeeId, db.DeviceId);

        var saved = Value(await controller.Save(new PreferencesRequest { Theme = "nord", BoxNumberFormat = "padded" },
            CancellationToken.None));

        Assert.Equal(new Preferences("nord", "padded"), saved);
        Assert.Equal(saved, Value(await controller.Get(CancellationToken.None)));
        Assert.Equal(new Preferences("rift", "short"),
            Value(await ControllerFor(other, db.DeviceId).Get(CancellationToken.None)));
        Assert.Empty(await db.RowsAsync(employeeId: db.EmployeeId));
    }
}
