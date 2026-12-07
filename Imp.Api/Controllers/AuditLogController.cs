using Dapper;
using Imp.Api.Data;
using Imp.Api.Errors;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Imp.Api.Controllers;

// Takes session token and needs Master mode
[ApiController]
[Route("api/audit-log")]
[Authorize(Policy = AuthPolicies.Session)]

public class AuditLogController : ControllerBase {
    private readonly IDbConnectionFactory db;

    public AuditLogController(IDbConnectionFactory db) {
        this.db = db;
    }

    // GET /api/audit-log. Newest entries first
    [HttpGet]
    [RequireMasterMode]
    public async Task<IActionResult> Get(string? before, string? limit, CancellationToken ct) {
        // Read as text and parsed, incorrect value throws error
        int? beforeId = null;
        if (before != null) {
            if (!int.TryParse(before, out var parsed)) {
                throw ApiError.BadRequest("Before must be a number.");
            }
            beforeId = parsed;
        }

        var pageSize = 50;
        if (limit != null) {
            if (!int.TryParse(limit, out pageSize) || pageSize < 1 || pageSize > 200) {
                throw ApiError.BadRequest("Limit must be a number from 1 to 200.");
            }
        }

        await using var connection = await db.OpenConnectionAsync(ct);
        var rows = (await connection.QueryAsync<AuditLogRow>(new CommandDefinition("""
            SELECT
                a.id, a.timestamp,
                a.employee_id, e.name AS employee_name,
                a.is_elevated,
                a.device_id, d.device_name,
                a.action_type, a.target_type, a.target_id, a.target_label, a.details
            FROM AUDIT_LOG AS a
            JOIN EMPLOYEE_ACCOUNT AS e ON e.id = a.employee_id
            JOIN DEVICE AS d ON d.id = a.device_id
            WHERE (@before IS NULL OR a.id < @before)
            ORDER BY a.id DESC
            LIMIT @take
            """,
            new { before = beforeId, take = pageSize + 1 },
            cancellationToken: ct))).ToList();
        
        // Extra row comes back when older entries exist
        int? nextBefore = null;
        if (rows.Count > pageSize) {
            rows.RemoveAt(pageSize);
            nextBefore = rows[^1].Id;
        }

        var entries = rows.Select(AuditLogEntry.FromRow);
        return Ok(new {entries, nextBefore });
    }
}