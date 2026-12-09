namespace Imp.Api.Models;

// One row from the GET /api/devices query, one property per column. DeviceListItem.FromRow turns it into the JSON shape.
public class DeviceListRow {
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool IsThisTablet { get; set; }
    public int? ActiveEmployeeId { get; set; }
    public string? ActiveEmployeeName { get; set; }
    public bool IsElevated { get; set; }
    public DateTime LastActivityAt { get; set; }
}
