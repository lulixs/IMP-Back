using Dapper;
using Imp.Api.Data;
using Imp.Api.Models;
using Imp.Api.Security;
using Imp.Api.Errors;
using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MySqlConnector;

namespace Imp.Api.Controllers;

// Categories, from docs/api/categories.md. Takes the session token.
[ApiController]
[Route("api/categories")]
[Authorize(Policy = AuthPolicies.Session)]
public class CategoriesController : ControllerBase {
    private readonly IDbConnectionFactory db;

    private const string NameTaken = "A category with this name already exists. Choose another name.";

    public CategoriesController(IDbConnectionFactory db) {
        this.db = db;
    }

    // GET /api/categories. Every category, sorted by name, with how many active and soft-deleted boxes use it.
    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct) {
        await using var connection = await db.OpenConnectionAsync(ct);
        var categories = await connection.QueryAsync<CategoryListItem>(new CommandDefinition("""
            SELECT
                c.id, c.name, c.symbol,
                COUNT(CASE WHEN b.id IS NOT NULL AND b.deleted_at IS NULL THEN 1 END) AS active_box_count,
                COUNT(b.deleted_at) AS deleted_box_count
            FROM CATEGORY AS c
            LEFT JOIN BOX AS b ON b.category_id = c.id
            GROUP BY c.id
            ORDER BY c.name
            """,
            cancellationToken: ct));
        return Ok(new { categories });
    }

    // POST api/categories Adds a category. Any employee can do it. Used by the New category dialog
    [HttpPost]
    public async Task<IActionResult> AddCategory(NewCategoryRequest request, CancellationToken ct) {
        // An empty body leaves request null, and the name check below then answers "Enter a category name."
        request ??= new NewCategoryRequest();
        Clean(request);
        CheckFields(request);

        int employeeId = User.GetEmployeeId()!.Value;
        int deviceId = User.GetDeviceId()!.Value;
        await using var connection = await db.OpenConnectionAsync(ct);

        await using var transaction = await connection.BeginTransactionAsync(ct);

        await EnsureNameFreeAsync(connection, transaction, request.Name!, excludeId: null, ct);
        bool isElevated = await IsElevatedAsync(connection, transaction, deviceId, ct);

        int catId;
        try {
            catId = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                """
                INSERT INTO CATEGORY (name, symbol)
                VALUES (@name, @symbol);
                SELECT LAST_INSERT_ID();
                """,
                new { name = request.Name, symbol = request.Symbol },
                cancellationToken: ct, transaction: transaction
            ));
        } catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) {
            // Someone added the same name after the check above. The UNIQUE column is the last guard.
            throw ApiError.Conflict(NameTaken);
        }

        // no details for ADDED. The label is the name (categories.md)
        await AuditLog.WriteAsync(connection, new AuditEntry {
            EmployeeId = employeeId,
            IsElevated = isElevated,
            DeviceId = deviceId,
            ActionType = AuditAction.ADDED,
            TargetType = AuditTarget.CATEGORY,
            TargetId = catId,
            TargetLabel = request.Name!,
        }, transaction, ct);

        await transaction.CommitAsync(ct);

        // 201 with the new category, without the two counts
        return StatusCode(StatusCodes.Status201Created,
            new CategorySummary { Id = catId, Name = request.Name!, Symbol = request.Symbol });
    }

    // PUT /api/categories/{id}. Changes a category's name and symbol.
    [HttpPut("{id:int}")]
    public async Task<IActionResult> EditCategory(int id, EditCategoryRequest request, CancellationToken ct) {
        request ??= new EditCategoryRequest();
        Clean(request);
        CheckFields(request);

        int employeeId = User.GetEmployeeId()!.Value;
        int deviceId = User.GetDeviceId()!.Value;
        await using var connection = await db.OpenConnectionAsync(ct);

        await using var transaction = await connection.BeginTransactionAsync(ct);

        // lock category row till commit, so simultaneous saves queue up
        var old = await connection.QuerySingleOrDefaultAsync<CategorySummary>(new CommandDefinition(
            """
            SELECT *
            FROM CATEGORY AS c
            WHERE c.id = @id
            FOR UPDATE OF c
            """,
            new { id }, transaction, cancellationToken: ct
        ));

        if (old == null) throw ApiError.NotFound("This category doesn't exist.");

        // A category may keep its own name, or change only its capital letters
        await EnsureNameFreeAsync(connection, transaction, request.Name!, excludeId: id, ct);

        // details per entry (D-196, D-197)
        var editedChanges = new List<Change>();

        if (request.Name != old.Name)
            editedChanges.Add(new("name", old.Name, request.Name));

        if (request.Symbol != old.Symbol)
            editedChanges.Add(new("symbol", old.Symbol, request.Symbol));

        try {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE CATEGORY
                SET name = @name, symbol = @symbol
                WHERE id = @id
                """,
                new { id, name = request.Name, symbol = request.Symbol },
                transaction, cancellationToken: ct
            ));
        } catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) {
            throw ApiError.Conflict(NameTaken);
        }

        bool isElevated = await IsElevatedAsync(connection, transaction, deviceId, ct);

        AuditEntry Entry(AuditAction action, List<Change>? changes) => new() {
            EmployeeId = employeeId,
            IsElevated = isElevated,
            DeviceId = deviceId,
            ActionType = action,
            TargetType = AuditTarget.CATEGORY,
            TargetId = id,
            TargetLabel = $"{request.Name}",
            // empty list = null
            Details = changes is { Count: > 0 } ? JsonSerializer.Serialize(new { changes }, detailsJson) : null,
        };

        if (editedChanges.Count > 0)
            await AuditLog.WriteAsync(connection, Entry(AuditAction.EDITED, editedChanges), transaction, ct);

        await transaction.CommitAsync(ct);

        return Ok(new CategorySummary { Id = id, Name = request.Name!, Symbol = request.Symbol });
    }

    // DELETE /api/categories/{id}. Deletes a category permanently. Master mode only
    [RequireMasterMode]
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> DeleteCategory(int id, CancellationToken ct) {
        int employeeId = User.GetEmployeeId()!.Value;
        int deviceId = User.GetDeviceId()!.Value;
        await using var connection = await db.OpenConnectionAsync(ct);

        await using var transaction = await connection.BeginTransactionAsync(ct);

        // null = no category. The lock keeps a box from being added to it until this finishes.
        string? name = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT name FROM CATEGORY WHERE id = @id FOR UPDATE",
            new { id }, transaction, cancellationToken: ct
        ));

        if (name == null) throw ApiError.NotFound("This category doesn't exist.");

        // Every box that uses the category, active or soft-deleted, sorted by box number
        var boxes = (await connection.QueryAsync<BoxConflictSummary>(new CommandDefinition(
            """
            SELECT id, deleted_at IS NOT NULL AS is_deleted
            FROM BOX
            WHERE category_id = @id
            ORDER BY id
            """,
            new { id }, transaction, cancellationToken: ct
        ))).ToList();

        if (boxes.Count > 0)
            throw ApiError.Conflict("These boxes still use this category. Move the active boxes to another category, and permanently delete or restore and move the deleted ones first.", details: new { boxes });

        await connection.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM CATEGORY
            WHERE id = @id
            """,
            new { id }, transaction, cancellationToken: ct
        ));

        // no details for PERMANENTLY_DELETED
        await AuditLog.WriteAsync(connection, new AuditEntry {
            EmployeeId = employeeId,
            IsElevated = await IsElevatedAsync(connection, transaction, deviceId, ct),
            DeviceId = deviceId,
            ActionType = AuditAction.PERMANENTLY_DELETED,
            TargetType = AuditTarget.CATEGORY,
            TargetId = id,
            TargetLabel = name,
        }, transaction, ct);

        await transaction.CommitAsync(ct);

        return NoContent();
    }

    private record Change(string Field, object? From, object? To);

    // camelCase keys
    private static readonly JsonSerializerOptions detailsJson = new(JsonSerializerDefaults.Web);

    // Trims the name, and trims the symbol with a blank one becoming null (categories.md)
    private static void Clean(CategoryFields request) {
        request.Name = request.Name?.Trim();
        request.Symbol = string.IsNullOrWhiteSpace(request.Symbol) ? null : request.Symbol.Trim();
    }

    private static void CheckFields(CategoryFields request) {
        if (request.Name == null || request.Name.Length == 0)
            throw ApiError.BadRequest("Enter a category name.");
        if (request.Name.Length > 100)
            throw ApiError.BadRequest("Category names can be at most 100 characters.");
        if (!request.Name.Any(char.IsLetter))
            throw ApiError.BadRequest("A category name needs at least one letter.");
        if (request.Symbol?.Length > 16)
            throw ApiError.BadRequest("Choose one emoji for the symbol.");
    }

    // 409 if another category already has this name, ignoring capital letters.
    // excludeId is the category being edited, which may keep its own name.
    private static async Task EnsureNameFreeAsync(DbConnection connection, DbTransaction transaction,
            string name, int? excludeId, CancellationToken ct) {
        var takenBy = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            """
            SELECT id FROM CATEGORY
            WHERE LOWER(name) = LOWER(@name) AND (@excludeId IS NULL OR id <> @excludeId)
            LIMIT 1
            """,
            new { name, excludeId }, transaction, cancellationToken: ct));
        if (takenBy != null) throw ApiError.Conflict(NameTaken);
    }

    private static Task<bool> IsElevatedAsync(DbConnection connection, DbTransaction transaction,
            int deviceId, CancellationToken ct) =>
        connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT is_elevated FROM DEVICE WHERE id = @deviceId", new { deviceId }, transaction, cancellationToken: ct));
}
