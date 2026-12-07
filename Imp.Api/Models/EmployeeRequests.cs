namespace Imp.Api.Models;

// POST /api/employees. Both fields are required.
public class NewEmployeeRequest {
    public string? Name { get; set; }
    public string? Pin { get; set; }
}

// PUT /api/employees/{id}. The name is required. A null pin keeps the current PIN.
public class EditEmployeeRequest {
    public string? Name { get; set; }
    public string? Pin { get; set; }
}
