using System.Text.Json;
using Dapper;
using Imp.Api.Data;
using Imp.Api.Errors;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Imp.Api.Controllers;

// The store-wide settings from docs/api/settings.md: the alert threshold, idle sign-out, how long session and device
// tokens last, and the default tablet theme for the screens shown while no one is signed in. Everyone can read them,
// and only Master mode can change them.
[ApiController]
[Route("api/settings")]
[Authorize(Policy = AuthPolicies.Session)]
public class SettingsController : ControllerBase {
    // The limits and sentences from settings.md, in the order they are checked.
    public const int MaxAlertThresholdDays = 365;
    public const int MaxIdleTimeoutMinutes = 60;
    public const int MaxSessionTokenHours = 24;
    public const int MaxDeviceTokenDays = 365;

    public const string AlertThresholdError = "The alert threshold must be 1 to 365 days.";
    public const string IdleTimeoutError = "Idle sign-out must be 1 to 60 minutes.";
    public const string SessionHoursError = "Session length must be 1 to 24 hours.";
    public const string DeviceDaysError = "Tablet sign-in must be 1 to 365 days.";
    public const string DefaultTabletThemeError = "Choose a default tablet theme.";

    private const string SelectSettings = """
        SELECT alert_threshold_days, idle_timeout_minutes, session_token_hours, device_token_days,
               LOWER(default_tablet_theme) AS default_tablet_theme
        FROM MASTER_ACCOUNT WHERE id = 1
        """;

    private readonly IDbConnectionFactory db;

    public SettingsController(IDbConnectionFactory db) {
        this.db = db;
    }

    // GET /api/settings. Any signed-in employee.
    [HttpGet]
    public async Task<ActionResult<StoreSettings>> Get(CancellationToken ct) {
        await using var connection = await db.OpenConnectionAsync(ct);
        // A session token means first-time setup has run, so the row exists.
        var settings = await connection.QuerySingleAsync<StoreSettings>(new CommandDefinition(SelectSettings, cancellationToken: ct));
        return Ok(settings);
    }

    // PUT /api/settings. Master mode only. Saves all five and writes one MASTER EDITED entry if anything changed.
    [HttpPut]
    [RequireMasterMode]
    public async Task<ActionResult<StoreSettings>> Save(SettingsRequest request, CancellationToken ct) {
        var wanted = Validate(request);
        var employeeId = User.GetEmployeeId()!.Value;
        var deviceId = User.GetDeviceId()!.Value;

        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Locked, so two tablets saving at once can't both compare against the same old values.
        var old = await connection.QuerySingleAsync<StoreSettings>(new CommandDefinition(
            SelectSettings + " FOR UPDATE", transaction: transaction, cancellationToken: ct));

        var changes = new List<Change>();
        if (wanted.AlertThresholdDays != old.AlertThresholdDays)
            changes.Add(new("alertThresholdDays", old.AlertThresholdDays, wanted.AlertThresholdDays));
        if (wanted.IdleTimeoutMinutes != old.IdleTimeoutMinutes)
            changes.Add(new("idleTimeoutMinutes", old.IdleTimeoutMinutes, wanted.IdleTimeoutMinutes));
        if (wanted.SessionTokenHours != old.SessionTokenHours)
            changes.Add(new("sessionTokenHours", old.SessionTokenHours, wanted.SessionTokenHours));
        if (wanted.DeviceTokenDays != old.DeviceTokenDays)
            changes.Add(new("deviceTokenDays", old.DeviceTokenDays, wanted.DeviceTokenDays));
        if (wanted.DefaultTabletTheme != old.DefaultTabletTheme)
            changes.Add(new("defaultTabletTheme", old.DefaultTabletTheme, wanted.DefaultTabletTheme));

        // Nothing changed: no write and no audit entry.
        if (changes.Count == 0) {
            await transaction.RollbackAsync(ct);
            return Ok(old);
        }

        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE MASTER_ACCOUNT
            SET alert_threshold_days = @AlertThresholdDays, idle_timeout_minutes = @IdleTimeoutMinutes,
                session_token_hours = @SessionTokenHours, device_token_days = @DeviceTokenDays,
                default_tablet_theme = UPPER(@DefaultTabletTheme)
            WHERE id = 1
            """, wanted, transaction, cancellationToken: ct));

        await AuditLog.WriteAsync(connection, new AuditEntry {
            EmployeeId = employeeId,
            // [RequireMasterMode] let the request through, so Master mode is on.
            IsElevated = true,
            DeviceId = deviceId,
            ActionType = AuditAction.EDITED,
            TargetType = AuditTarget.MASTER,
            TargetId = 1,
            TargetLabel = "Master account",
            Details = JsonSerializer.Serialize(new { changes }, detailsJson),
        }, transaction, ct);

        await transaction.CommitAsync(ct);
        return Ok(wanted);
    }

    // Checks each field against settings.md, in the contract's order, and throws the first problem as a 400.
    public static StoreSettings Validate(SettingsRequest request) {
        static bool InRange(int? value, int max) => value is >= 1 && value <= max;

        if (!InRange(request.AlertThresholdDays, MaxAlertThresholdDays)) throw ApiError.BadRequest(AlertThresholdError);
        if (!InRange(request.IdleTimeoutMinutes, MaxIdleTimeoutMinutes)) throw ApiError.BadRequest(IdleTimeoutError);
        if (!InRange(request.SessionTokenHours, MaxSessionTokenHours)) throw ApiError.BadRequest(SessionHoursError);
        if (!InRange(request.DeviceTokenDays, MaxDeviceTokenDays)) throw ApiError.BadRequest(DeviceDaysError);
        // Any letter case is accepted, and the answer is lowercase, as in PreferencesController.
        var defaultTabletTheme = request.DefaultTabletTheme?.Trim().ToLowerInvariant();
        if (defaultTabletTheme is null || !PreferencesController.Themes.Contains(defaultTabletTheme)) {
            throw ApiError.BadRequest(DefaultTabletThemeError);
        }

        return new StoreSettings {
            AlertThresholdDays = request.AlertThresholdDays!.Value,
            IdleTimeoutMinutes = request.IdleTimeoutMinutes!.Value,
            SessionTokenHours = request.SessionTokenHours!.Value,
            DeviceTokenDays = request.DeviceTokenDays!.Value,
            DefaultTabletTheme = defaultTabletTheme,
        };
    }

    // One audit change: {"field", "from", "to"}, as in the Audit details section of boxes.md.
    private record Change(string Field, object? From, object? To);

    // camelCase keys
    private static readonly JsonSerializerOptions detailsJson = new(JsonSerializerDefaults.Web);
}
