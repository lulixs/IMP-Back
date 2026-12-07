using Dapper;
using Imp.Api.Data;
using Imp.Api.Errors;
using Imp.Api.Models;
using Imp.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Imp.Api.Controllers;

// Deleted Items, from docs/api/deleted-items.md. Takes the session token, and every endpoint here needs Master mode,
// so [RequireMasterMode] is on the class: an endpoint added later can't forget it.
// Kept apart from BoxController so box search never has to return soft-deleted boxes (D-205).
[ApiController]
[Route("api/deleted-boxes")]
[Authorize(Policy = AuthPolicies.Session)]
[RequireMasterMode]
public class DeletedBoxesController : ControllerBase {
    private readonly IDbConnectionFactory db;

    public DeletedBoxesController(IDbConnectionFactory db) {
        this.db = db;
    }

    // GET /api/deleted-boxes. Every soft-deleted box in the full box shape, most recently deleted first,
    // with the box number breaking ties (two boxes deleted in the same second).
    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct) {
        await using var connection = await db.OpenConnectionAsync(ct);
        var rows = await connection.QueryAsync<BoxSummary>(new CommandDefinition(
            BoxQuery.Select + " WHERE b.deleted_at IS NOT NULL ORDER BY b.deleted_at DESC, b.id",
            new { today = StoreClock.Today() }, cancellationToken: ct));
        return Ok(new { boxes = rows.Select(Box.FromRow) });
    }

    // POST /api/deleted-boxes/{id}/restore. Brings a soft-deleted box back, racked or unracked as it was, with its
    // storage time still counted from racked_since. Returns the box in the full shape.
    [HttpPost("{id:int}/restore")]
    public async Task<IActionResult> Restore(int id, CancellationToken ct) {
        int employeeId = User.GetEmployeeId()!.Value;
        int deviceId = User.GetDeviceId()!.Value;
        await using var connection = await db.OpenConnectionAsync(ct);

        await using var transaction = await connection.BeginTransactionAsync(ct);

        // Lock the row until commit, so two restores of the same box queue up and the second gets the 404.
        // null = no box with this number
        bool? deleted = await connection.ExecuteScalarAsync<bool?>(new CommandDefinition(
            "SELECT deleted_at IS NOT NULL FROM BOX WHERE id = @id FOR UPDATE",
            new { id }, transaction, cancellationToken: ct));

        if (deleted == null) throw ApiError.NotFound("This box doesn't exist.");
        if (!deleted.Value) throw ApiError.NotFound("This box isn't in Deleted Items.");

        // A restore is a change, as a soft delete is (D-176, D-201), so last_updated_at moves forward the way every
        // box save moves it (D-212): at least one second, so the box always gets a new lastUpdatedAt.
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE BOX
            SET last_updated_at = GREATEST(UTC_TIMESTAMP(), COALESCE(last_updated_at + INTERVAL 1 SECOND, UTC_TIMESTAMP())),
                last_updated_by = @employeeId,
                deleted_at = NULL, deleted_by = NULL
            WHERE id = @id
            """,
            new { id, employeeId }, transaction, cancellationToken: ct));

        // IsElevated is always true here, because [RequireMasterMode] already checked it. No details for RESTORED
        await AuditLog.WriteAsync(connection, new AuditEntry {
            EmployeeId = employeeId,
            IsElevated = true,
            DeviceId = deviceId,
            ActionType = AuditAction.RESTORED,
            TargetType = AuditTarget.BOX,
            TargetId = id,
            TargetLabel = $"#{id}",
        }, transaction, ct);

        await transaction.CommitAsync(ct);

        return Ok((await BoxQuery.LoadAsync(connection, id, ct))!);
    }
}
