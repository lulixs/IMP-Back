using System.Data.Common;
using Dapper;
using Imp.Api.Models;

namespace Imp.Api.Data;

// The one query that builds the full box shape in docs/api/boxes.md, shared by every endpoint that returns boxes
// (boxes now, deleted items and alerts next). Callers add their own WHERE and ORDER BY after Select, and pass
// @today as StoreClock.Today(), which days_stored and stored_too_long count from.
public static class BoxQuery {
    public const string Select = """
        SELECT 
            b.*, 
            c.name as cat_name, c.symbol as cat_symbol,
            bu.name as building_name,
            cb.name as created_by_name,
            ub.name as last_updated_by_name,
            db.name as deleted_by_name,
            DATEDIFF(@today, b.racked_since) as days_stored,
            b.is_racked AND (DATEDIFF(@today, b.racked_since) >= m.alert_threshold_days) as stored_too_long 
        FROM BOX as b
            JOIN CATEGORY as c ON b.category_id = c.id
            JOIN BUILDING as bu ON b.building_id = bu.id
            JOIN EMPLOYEE_ACCOUNT as cb ON b.created_by = cb.id
            LEFT JOIN EMPLOYEE_ACCOUNT as ub ON b.last_updated_by = ub.id
            LEFT JOIN EMPLOYEE_ACCOUNT as db ON b.deleted_by = db.id
            CROSS JOIN MASTER_ACCOUNT as m
    """;

    // One box in the full shape, soft-deleted or not. null = no box has this number
    public static async Task<Box?> LoadAsync(DbConnection connection, int id, CancellationToken ct) {
        var row = await connection.QuerySingleOrDefaultAsync<BoxSummary>(new CommandDefinition(
            Select + " WHERE b.id = @id", new { id, today = StoreClock.Today() }, cancellationToken: ct));
        return row == null ? null : Box.FromRow(row);
    }
}
