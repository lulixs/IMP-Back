namespace Imp.Api.Models;

// The five store-wide settings on the MASTER_ACCOUNT row, in the JSON shape from docs/api/settings.md. The tablet
// theme is lowercase, like the preferences' theme.
public class StoreSettings {
    public int AlertThresholdDays { get; set; }
    public int IdleTimeoutMinutes { get; set; }
    public int SessionTokenHours { get; set; }
    public int DeviceTokenDays { get; set; }
    public string DefaultTabletTheme { get; set; } = "rift";
}
