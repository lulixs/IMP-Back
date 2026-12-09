namespace Imp.Api.Models;

// One tablet in GET /api/devices (docs/api/devices.md), for the Signed-in Devices page.
public class DeviceListItem {
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool IsThisTablet { get; set; }
    public EmployeeSummary? ActiveEmployee { get; set; }
    public bool IsElevated { get; set; }
    public DateTime LastActivityAt { get; set; }

    // Nested shape of the row. activeEmployee is null when no one is signed in on the tablet.
    public static DeviceListItem FromRow(DeviceListRow row) {
        var employee = row.ActiveEmployeeId == null
            ? null
            : new EmployeeSummary { Id = row.ActiveEmployeeId.Value, Name = row.ActiveEmployeeName ?? "" };
        return new DeviceListItem {
            Id = row.Id,
            Name = row.Name,
            IsThisTablet = row.IsThisTablet,
            ActiveEmployee = employee,
            // The contract says always false with no one signed in. Sign-out already clears is_elevated,
            // so this only matters if a row is ever left half updated.
            IsElevated = employee != null && row.IsElevated,
            // MySQL sends DATETIME without a time zone. The column holds UTC, so marking it makes the JSON end in Z.
            LastActivityAt = DateTime.SpecifyKind(row.LastActivityAt, DateTimeKind.Utc),
        };
    }
}
