namespace Imp.Api.Models;

// The four store-wide settings on the MASTER_ACCOUNT row, in the JSON shape from docs/api/settings.md.
public class StoreSettings {
    public int AlertThresholdDays { get; set; }
    public int IdleTimeoutMinutes { get; set; }
    public int SessionTokenHours { get; set; }
    public int DeviceTokenDays { get; set; }
}
