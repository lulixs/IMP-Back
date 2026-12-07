namespace Imp.Api.Models;

// One employee, the shape in docs/api/accounts.md. The PIN hash is never part of it.
public class EmployeeRecord {
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool IsActivated { get; set; }

    // The database stores UTC, but MySqlConnector hands back a DateTime with no kind. Marking it UTC makes the
    // JSON end in Z, as the contract says.
    private DateTime? lastSignInAt;
    public DateTime? LastSignInAt {
        get => lastSignInAt;
        set => lastSignInAt = value is null ? null : DateTime.SpecifyKind(value.Value, DateTimeKind.Utc);
    }
}
