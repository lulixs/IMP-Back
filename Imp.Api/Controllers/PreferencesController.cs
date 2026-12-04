using Dapper;
using Imp.Api.Data;
using Imp.Api.Errors;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Imp.Api.Controllers;

// The signed-in employee's own theme and box number style, from docs/api/preferences.md. Each employee reads and
// changes only their own row, Master mode or not. No audit entries: these are personal display choices.
[ApiController]
[Route("api/preferences")]
[Authorize(Policy = AuthPolicies.Session)]
public class PreferencesController : ControllerBase {
    public const string ThemeError = "Choose a theme.";
    public const string BoxNumberFormatError = "Choose how box numbers are shown.";

    // The JSON values, lowercase. The database stores them in capitals, as in schema.sql's ENUMs.
    public static readonly string[] Themes = ["core", "rift", "nord"];
    public static readonly string[] BoxNumberFormats = ["short", "padded"];

    private readonly IDbConnectionFactory db;

    public PreferencesController(IDbConnectionFactory db) {
        this.db = db;
    }

    // GET /api/preferences
    [HttpGet]
    public async Task<ActionResult<Preferences>> Get(CancellationToken ct) {
        var employeeId = User.GetEmployeeId()!.Value;
        await using var connection = await db.OpenConnectionAsync(ct);
        return Ok(await ReadAsync(connection, employeeId, ct));
    }

    // PUT /api/preferences
    [HttpPut]
    public async Task<ActionResult<Preferences>> Save(PreferencesRequest request, CancellationToken ct) {
        var wanted = Validate(request);
        var employeeId = User.GetEmployeeId()!.Value;

        await using var connection = await db.OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE EMPLOYEE_ACCOUNT SET theme = @theme, box_number_format = @format WHERE id = @employeeId",
            new { theme = wanted.Theme.ToUpperInvariant(), format = wanted.BoxNumberFormat.ToUpperInvariant(), employeeId },
            cancellationToken: ct));

        return Ok(await ReadAsync(connection, employeeId, ct));
    }

    // Throws the contract's 400 for a missing or unknown value. Accepts any letter case, and answers in lowercase.
    public static Preferences Validate(PreferencesRequest request) {
        var theme = request.Theme?.Trim().ToLowerInvariant();
        var format = request.BoxNumberFormat?.Trim().ToLowerInvariant();
        if (theme is null || !Themes.Contains(theme)) throw ApiError.BadRequest(ThemeError);
        if (format is null || !BoxNumberFormats.Contains(format)) throw ApiError.BadRequest(BoxNumberFormatError);
        return new Preferences(theme, format);
    }

    // TokenEvents has already checked that this employee exists and is activated, so the row is there.
    private static async Task<Preferences> ReadAsync(System.Data.Common.DbConnection connection, int employeeId,
        CancellationToken ct) {
        var row = await connection.QuerySingleAsync<PreferencesRow>(new CommandDefinition(
            "SELECT theme, box_number_format FROM EMPLOYEE_ACCOUNT WHERE id = @employeeId",
            new { employeeId }, cancellationToken: ct));
        return new Preferences(row.Theme.ToLowerInvariant(), row.BoxNumberFormat.ToLowerInvariant());
    }

    internal sealed class PreferencesRow {
        public string Theme { get; set; } = "";
        public string BoxNumberFormat { get; set; } = "";
    }
}
