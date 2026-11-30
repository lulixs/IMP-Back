using Dapper;
using Imp.Api.Data;
using Imp.Api.Models;
using Imp.Api.Security;
using Imp.Api.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MySqlConnector;

namespace Imp.Api.Controllers;

// Buildings, from docs/api/buildings.md. Takes the session token. Adding and removing need Master mode.
[ApiController]
[Route("api/buildings")]
[Authorize(Policy = AuthPolicies.Session)]
public class BuildingsController : ControllerBase {
    private readonly IDbConnectionFactory db;

    public BuildingsController(IDbConnectionFactory db) {
        this.db = db;
    }

    // GET /api/buildings. Every building, sorted by name, with how many active and soft-deleted boxes use it.
    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct) {
        await using var connection = await db.OpenConnectionAsync(ct);
        var buildings = await connection.QueryAsync<BuildingListItem>(new CommandDefinition("""
            SELECT
                bu.id, bu.name,
                COUNT(CASE WHEN b.id IS NOT NULL AND b.deleted_at IS NULL THEN 1 END) AS active_box_count,
                COUNT(b.deleted_at) AS deleted_box_count
            FROM BUILDING AS bu
            LEFT JOIN BOX AS b ON b.building_id = bu.id
            GROUP BY bu.id
            ORDER BY bu.name
            """,
            cancellationToken: ct));
        return Ok(new { buildings });
    }

    // POST /api/buildings. Master mode only. Adds a building and writes BUILDING ADDED.
    [HttpPost]
    [RequireMasterMode]
    public async Task<IActionResult> Add(NewBuildingRequest request, CancellationToken ct) {
        // Spaces around name don't count, missing name is treated as blank
        var name = request.Name?.Trim() ?? "";
        if (name.Length == 0) {
            throw ApiError.BadRequest("Enter a building name.");
        }
        if (name.Length > 100) {
            throw ApiError.BadRequest("Building names can be at most 100 characters.");
        }

        // One transaction, so building and audit entry are saved together or not at all.
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // The name column is UNIQUE and ignores capitals, so MySQL itself refuses a duplicate
        // Also covers two tablets adding the same name at once
        int buildingId;
        try {
            buildingId = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
              "INSERT INTO BUILDING (name) VALUES (@name); SELECT LAST_INSERT_ID();",
              new { name }, transaction, cancellationToken: ct));
        } catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) {
            throw ApiError.Conflict("A building with this name already exists. Choose another name.");
        }

        // IsElevated is always true here, because [RequireMasterMode] already checked it
        await AuditLog.WriteAsync(connection, new AuditEntry {
            EmployeeId = User.GetEmployeeId()!.Value,
            IsElevated = true,
            DeviceId = User.GetDeviceId()!.Value,
            ActionType = AuditAction.ADDED,
            TargetType = AuditTarget.BUILDING,
            TargetId = buildingId,
            TargetLabel = name,
        }, transaction, ct);

        await transaction.CommitAsync(ct);

        // 201 Created. There's no GET for one building, can't use CreatedAtAction like the boxes do
        return StatusCode(201, new BuildingSummary { Id = buildingId, Name = name });
    }

    // DELETE /api/buildings/{id}. Master mode only. Removes a building no box uses, and writes BUILDING PERMANENTLY_DELETED
    [HttpDelete("{id:int}")]
    [RequireMasterMode]
    public async Task<IActionResult> Remove(int id, CancellationToken ct) {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // FOR UPDATE locks the building until we finish, so no one can put a box in it between the check and the delete
        // null = no building has this id
        string? name = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT name FROM BUILDING WHERE id = @id FOR UPDATE",
            new { id }, transaction, cancellationToken: ct));
        if (name == null) {
            throw ApiError.NotFound("This building doesn't exist.");
        }

        // Every box in this building, active or soft-deleted (a deleted box can be restored)
        var boxes = (await connection.QueryAsync<BoxConflictSummary>(new CommandDefinition(
            """
            SELECT id, deleted_at IS NOT NULL AS is_deleted
            FROM BOX
            WHERE building_id = @id
            ORDER BY id
            """,
            new { id }, transaction, cancellationToken: ct))).ToList();

        // The app shows these boxes under the message.\
        if (boxes.Count > 0) {
            throw ApiError.Conflict("Boxes still use this building. Move the active boxes to another building. Restore and move the deleted boxes, or delete them permanently.",
            details: new { boxes });
        }

        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM BUILDING WHERE id = @id", new { id }, transaction, cancellationToken: ct));

        // The label is the name, since the building row is gone after this.\
        await AuditLog.WriteAsync(connection, new AuditEntry {
            EmployeeId = User.GetEmployeeId()!.Value,
            IsElevated = true,
            DeviceId = User.GetDeviceId()!.Value,
            ActionType = AuditAction.PERMANENTLY_DELETED,
            TargetType = AuditTarget.BUILDING,
            TargetId = id,
            TargetLabel = name,
        }, transaction, ct);
        await transaction.CommitAsync(ct);

        return NoContent();
    }
}
