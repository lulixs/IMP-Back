using System.Text.Json;

namespace Imp.Api.Models;

// One entry in GET /api/audit-log
public class AuditLogEntry {
    public int Id { get; set; }
    public DateTime Timestamp { get; set; }
    public EmployeeSummary Employee { get; set; } = new();
    public bool IsElevated { get; set; }
    public DeviceSummary Device { get; set; } = new();
    public string Action { get; set; } = "";
    public string TargetType { get; set; } = "";
    public int TargetId { get; set; }
    public string TargetLabel { get; set; } = "";
    public JsonElement? Details { get; set; }

    // Nested shape of audit log
    public static AuditLogEntry FromRow(AuditLogRow row) {
        return new AuditLogEntry {
            Id = row.Id,
            Timestamp = DateTime.SpecifyKind(row.Timestamp, DateTimeKind.Utc),
            Employee = new EmployeeSummary { Id = row.EmployeeId, Name = row.EmployeeName },
            IsElevated = row.IsElevated,
            Device = new DeviceSummary { Id = row.DeviceId, Name = row.DeviceName},
            Action = row.ActionType,
            TargetType = row.TargetType,
            TargetId = row.TargetId,
            TargetLabel = row.TargetLabel,
            Details = row.Details == null ? null : JsonSerializer.Deserialize<JsonElement>(row.Details),
        };
    }
}