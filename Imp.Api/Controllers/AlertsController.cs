using Dapper;
using Imp.Api.Data;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Imp.Api.Controllers;

// GET /api/alerts, from docs/api/alerts.md: the boxes stored too long, for the Alerts page and the bottom bar's badge.
// Any employee can call it.
[ApiController]
[Route("api/alerts")]
[Authorize(Policy = AuthPolicies.Session)]
public class AlertsController : ControllerBase {
    // The same rule as stored_too_long in BoxQuery.Select and the dashboard's counts: racked, not soft-deleted, and
    // stored at least the threshold. Oldest rackedSince first, and the box number breaks ties.
    private const string AlertsQuery = BoxQuery.Select + """
         WHERE b.deleted_at IS NULL
           AND b.is_racked = TRUE
           AND DATEDIFF(@today, b.racked_since) >= m.alert_threshold_days
         ORDER BY b.racked_since, b.id
        """;

    private readonly IDbConnectionFactory db;

    public AlertsController(IDbConnectionFactory db) {
        this.db = db;
    }

    // GET /api/alerts
    [HttpGet]
    public async Task<ActionResult<AlertList>> Get(CancellationToken ct) {
        await using var connection = await db.OpenConnectionAsync(ct);

        // A session token means first-time setup has run, so the row exists.
        var alertThresholdDays = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT alert_threshold_days FROM MASTER_ACCOUNT WHERE id = 1", cancellationToken: ct));

        var rows = await connection.QueryAsync<BoxSummary>(new CommandDefinition(
            AlertsQuery, new { today = StoreClock.Today() }, cancellationToken: ct));

        return Ok(new AlertList(alertThresholdDays, rows.Select(Box.FromRow).ToList()));
    }
}
