using Dapper;
using Imp.Api.Data;
using Imp.Api.Errors;
using Imp.Api.Models;
using Imp.Api.Security;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MySqlConnector;

namespace Imp.Api.Controllers;

// Employees, from docs/api/auth.md (the sign-in list) and docs/api/accounts.md (the Master pages).
//
// There is no [Authorize] on the class, because GetActive takes the device token and everything else takes the
// session token. Each method names its own policy. The Master only ones also have [RequireMasterMode].
[ApiController]
[Route("api/employees")]
public class EmployeesController : ControllerBase {
    // The sentences for a bad name or PIN are the ones POST /api/setup uses (accounts.md).
    private const string EnterAName = "Enter an employee name of 1 to 100 characters.";
    private const string EnterAPin = "Enter a 6-digit PIN.";
    private const string NameTaken = "An employee with this name already exists. Choose another name.";
    private const string DoesNotExist = "This employee doesn't exist.";
    private const string OwnAccount = "You can't deactivate the account you're signed in with.";

    private const string EmployeeColumns = "id, name, is_activated, last_sign_in_at";

    private readonly IDbConnectionFactory db;
    private readonly IPasswordHasher hasher;

    public EmployeesController(IDbConnectionFactory db, IPasswordHasher hasher) {
        this.db = db;
        this.hasher = hasher;
    }

    // GET /api/employees/active. The names on the employee sign-in screen: every activated employee,
    // sorted by name. Deactivated employees are left out.
    [HttpGet("active")]
    [Authorize(Policy = AuthPolicies.Device)]
    public async Task<IActionResult> GetActive(CancellationToken ct) {
        await using var connection = await db.OpenConnectionAsync(ct);
        var employees = await connection.QueryAsync<EmployeeSummary>(new CommandDefinition(
            "SELECT id, name FROM EMPLOYEE_ACCOUNT WHERE is_activated = TRUE ORDER BY name",
            cancellationToken: ct));
        return Ok(new { employees });
    }

    // GET /api/employees. Every employee, activated or not, sorted by name.
    [HttpGet]
    [Authorize(Policy = AuthPolicies.Session)]
    [RequireMasterMode]
    public async Task<IActionResult> GetAll(CancellationToken ct) {
        await using var connection = await db.OpenConnectionAsync(ct);
        var employees = await connection.QueryAsync<EmployeeRecord>(new CommandDefinition(
            $"SELECT {EmployeeColumns} FROM EMPLOYEE_ACCOUNT ORDER BY name",
            cancellationToken: ct));
        return Ok(new { employees });
    }

    // POST /api/employees. Adds an activated employee. The PIN is hashed with bcrypt (cost 12) and never saved as is.
    [HttpPost]
    [Authorize(Policy = AuthPolicies.Session)]
    [RequireMasterMode]
    public async Task<IActionResult> AddEmployee(NewEmployeeRequest request, CancellationToken ct) {
        // An empty body leaves request null, and the name check below then answers "Enter an employee name."
        request ??= new NewEmployeeRequest();
        var name = request.Name?.Trim();
        CheckName(name);
        CheckPin(request.Pin);

        // Hashing takes a moment on purpose. It is done before the transaction, so no lock is held meanwhile.
        var pinHash = hasher.Hash(request.Pin!);

        int employeeId = User.GetEmployeeId()!.Value;
        int deviceId = User.GetDeviceId()!.Value;
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await EnsureNameFreeAsync(connection, transaction, name!, excludeId: null, ct);

        int newId;
        try {
            newId = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                """
                INSERT INTO EMPLOYEE_ACCOUNT (name, pin_hash)
                VALUES (@name, @pinHash);
                SELECT LAST_INSERT_ID();
                """,
                new { name, pinHash }, transaction, cancellationToken: ct));
        } catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) {
            // Someone added the same name after the check above. The UNIQUE column is the last guard.
            throw ApiError.Conflict(NameTaken);
        }

        // no details for ADDED. The label is the name (accounts.md)
        await AuditLog.WriteAsync(connection,
            await EntryAsync(connection, transaction, employeeId, deviceId, AuditAction.ADDED, newId, name!, null, ct),
            transaction, ct);

        await transaction.CommitAsync(ct);

        // 201 with the new employee: activated, and never signed in
        return StatusCode(StatusCodes.Status201Created,
            new EmployeeRecord { Id = newId, Name = name!, IsActivated = true, LastSignInAt = null });
    }

    // PUT /api/employees/{id}. Changes the name, the PIN, or both. A new PIN signs the employee out everywhere.
    [HttpPut("{id:int}")]
    [Authorize(Policy = AuthPolicies.Session)]
    [RequireMasterMode]
    public async Task<IActionResult> EditEmployee(int id, EditEmployeeRequest request, CancellationToken ct) {
        request ??= new EditEmployeeRequest();
        var name = request.Name?.Trim();
        CheckName(name);
        // A null pin keeps the current one. Anything else must be a good PIN, so "" is a 400.
        if (request.Pin is not null) CheckPin(request.Pin);

        var newPinHash = request.Pin is null ? null : hasher.Hash(request.Pin);

        int employeeId = User.GetEmployeeId()!.Value;
        int deviceId = User.GetDeviceId()!.Value;
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        // The lock makes two saves of the same employee queue up
        var old = await LockAsync(connection, transaction, id, ct)
            ?? throw ApiError.NotFound(DoesNotExist);

        // An employee may keep their own name, or change only its capital letters
        await EnsureNameFreeAsync(connection, transaction, name!, excludeId: id, ct);

        // details per entry (D-196, D-197). A PIN is never written down, only that it changed.
        var changes = new List<Change>();
        if (name != old.Name) changes.Add(new Change("name", old.Name, name));
        if (newPinHash is not null) changes.Add(new Change("pin", Note: "PIN changed"));

        // Nothing changed: the employee comes back as they were, with no save and no audit entry
        if (changes.Count == 0) return Ok(old);

        try {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE EMPLOYEE_ACCOUNT
                SET name = @name, pin_hash = COALESCE(@newPinHash, pin_hash)
                WHERE id = @id
                """,
                new { id, name, newPinHash }, transaction, cancellationToken: ct));
        } catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) {
            throw ApiError.Conflict(NameTaken);
        }

        // In case someone else knew the old PIN, the employee signs in again with the new one (D-206)
        if (newPinHash is not null)
            await SignOutEverywhereAsync(connection, transaction, id, ct);

        await AuditLog.WriteAsync(connection,
            await EntryAsync(connection, transaction, employeeId, deviceId, AuditAction.EDITED, id, name!, changes, ct),
            transaction, ct);

        await transaction.CommitAsync(ct);

        return Ok(new EmployeeRecord { Id = id, Name = name!, IsActivated = old.IsActivated, LastSignInAt = old.LastSignInAt });
    }

    // POST /api/employees/{id}/deactivate. The employee disappears from the sign-in screen and is signed out of
    // every tablet at once.
    [HttpPost("{id:int}/deactivate")]
    [Authorize(Policy = AuthPolicies.Session)]
    [RequireMasterMode]
    public async Task<IActionResult> Deactivate(int id, CancellationToken ct) {
        int employeeId = User.GetEmployeeId()!.Value;
        int deviceId = User.GetDeviceId()!.Value;
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var employee = await LockAsync(connection, transaction, id, ct)
            ?? throw ApiError.NotFound(DoesNotExist);

        // The one signed in on this tablet is the one making the request. This also means the last activated
        // employee can never be deactivated, so the store can't lock itself out (D-202).
        if (id == employeeId) throw ApiError.Conflict(OwnAccount);

        // Already deactivated: they come back as they are, with no audit entry
        if (!employee.IsActivated) return Ok(employee);

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE EMPLOYEE_ACCOUNT SET is_activated = FALSE WHERE id = @id",
            new { id }, transaction, cancellationToken: ct));

        await SignOutEverywhereAsync(connection, transaction, id, ct);

        // no details for DEACTIVATED
        await AuditLog.WriteAsync(connection,
            await EntryAsync(connection, transaction, employeeId, deviceId, AuditAction.DEACTIVATED, id, employee.Name, null, ct),
            transaction, ct);

        await transaction.CommitAsync(ct);

        employee.IsActivated = false;
        return Ok(employee);
    }

    // POST /api/employees/{id}/reactivate. The employee can sign in again with their old PIN.
    [HttpPost("{id:int}/reactivate")]
    [Authorize(Policy = AuthPolicies.Session)]
    [RequireMasterMode]
    public async Task<IActionResult> Reactivate(int id, CancellationToken ct) {
        int employeeId = User.GetEmployeeId()!.Value;
        int deviceId = User.GetDeviceId()!.Value;
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        var employee = await LockAsync(connection, transaction, id, ct)
            ?? throw ApiError.NotFound(DoesNotExist);

        // Already activated: they come back as they are, with no audit entry
        if (employee.IsActivated) return Ok(employee);

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE EMPLOYEE_ACCOUNT SET is_activated = TRUE WHERE id = @id",
            new { id }, transaction, cancellationToken: ct));

        // no details for ACTIVATED. Nobody is signed in by this: the employee does that with their PIN.
        await AuditLog.WriteAsync(connection,
            await EntryAsync(connection, transaction, employeeId, deviceId, AuditAction.ACTIVATED, id, employee.Name, null, ct),
            transaction, ct);

        await transaction.CommitAsync(ct);

        employee.IsActivated = true;
        return Ok(employee);
    }

    // One entry of "details": a name change has from and to, a PIN change only has the note
    private record Change(
        string Field,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? From = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? To = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Note = null);

    // camelCase keys
    private static readonly JsonSerializerOptions detailsJson = new(JsonSerializerDefaults.Web);

    // The name rule from accounts.md: 1 to 100 characters after trimming (the caller has already trimmed)
    private static void CheckName(string? trimmedName) {
        if (!InputRules.IsValidName(trimmedName)) throw ApiError.BadRequest(EnterAName);
    }

    // Exactly 6 digits, never trimmed
    private static void CheckPin(string? pin) {
        if (!InputRules.IsValidPin(pin)) throw ApiError.BadRequest(EnterAPin);
    }

    // The employee, locked until the transaction ends, or null if there is none with this id
    private static Task<EmployeeRecord?> LockAsync(DbConnection connection, DbTransaction transaction,
            int id, CancellationToken ct) =>
        connection.QuerySingleOrDefaultAsync<EmployeeRecord>(new CommandDefinition(
            $"SELECT {EmployeeColumns} FROM EMPLOYEE_ACCOUNT WHERE id = @id FOR UPDATE",
            new { id }, transaction, cancellationToken: ct));

    // 409 if another employee already has this name, ignoring capital letters. Deactivated employees keep
    // their names. excludeId is the employee being edited, who may keep their own name.
    private static async Task EnsureNameFreeAsync(DbConnection connection, DbTransaction transaction,
            string name, int? excludeId, CancellationToken ct) {
        var takenBy = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            """
            SELECT id FROM EMPLOYEE_ACCOUNT
            WHERE LOWER(name) = LOWER(@name) AND (@excludeId IS NULL OR id <> @excludeId)
            LIMIT 1
            """,
            new { name, excludeId }, transaction, cancellationToken: ct));
        if (takenBy != null) throw ApiError.Conflict(NameTaken);
    }

    // Signs the employee out of every tablet: each tablet that names them forgets them and drops Master mode,
    // so Signed-in Devices stops listing them. Their session tokens stop working at once, because every request
    // checks that the tablet still names the employee (auth.md).
    private static Task SignOutEverywhereAsync(DbConnection connection, DbTransaction transaction,
            int employeeId, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition(
            "UPDATE DEVICE SET active_employee_id = NULL, is_elevated = FALSE WHERE active_employee_id = @employeeId",
            new { employeeId }, transaction, cancellationToken: ct));

    // The audit entry for an action by the employee making the request, on their tablet. IsElevated is what the
    // tablet's Master mode is right now, which for these endpoints is always on.
    private static async Task<AuditEntry> EntryAsync(DbConnection connection, DbTransaction transaction,
            int actorId, int deviceId, AuditAction action, int targetId, string label,
            List<Change>? changes, CancellationToken ct) {
        var isElevated = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT is_elevated FROM DEVICE WHERE id = @deviceId", new { deviceId }, transaction, cancellationToken: ct));
        return new AuditEntry {
            EmployeeId = actorId,
            IsElevated = isElevated,
            DeviceId = deviceId,
            ActionType = action,
            TargetType = AuditTarget.EMPLOYEE,
            TargetId = targetId,
            TargetLabel = label,
            // no changes = null details
            Details = changes is { Count: > 0 } ? JsonSerializer.Serialize(new { changes }, detailsJson) : null,
        };
    }
}
