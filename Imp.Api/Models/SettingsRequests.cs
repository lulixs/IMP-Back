namespace Imp.Api.Models;

// Request bodies for docs/api/settings.md and docs/api/preferences.md.
//
// Every property is nullable on purpose, like AuthRequests.cs. A missing field then reaches the controller, which
// answers with the contract's sentence, instead of ASP.NET Core's general "The request body is invalid."

// PUT /api/settings
public class SettingsRequest {
    public int? AlertThresholdDays { get; set; }
    public int? IdleTimeoutMinutes { get; set; }
    public int? SessionTokenHours { get; set; }
    public int? DeviceTokenDays { get; set; }
    public string? DefaultTabletTheme { get; set; }
}

// PUT /api/preferences
public class PreferencesRequest {
    public string? Theme { get; set; }
    public string? BoxNumberFormat { get; set; }
}
