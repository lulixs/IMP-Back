namespace Imp.Api.Models;

// One row from the GET /api/audit-log, one property per colunmn
public class AuditLogRow {
    public int Id { get; set; }
    public DateTime Timestamp { get; set; }
    public int EmployeeId { get; set; }
    public string EmployeeName { get; set; } = "";
    public bool IsElevated { get; set; }
    public int DeviceId { get; set; }
    public string DeviceName { get; set; } = "";
    public string ActionType { get; set; } = "";
    public string TargetType { get; set; } = "";
    public int TargetId { get; set; }
    public string TargetLabel { get; set; } = "";
    public string? Details { get; set; }
}