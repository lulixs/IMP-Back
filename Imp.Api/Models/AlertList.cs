namespace Imp.Api.Models;

// The reply from GET /api/alerts (docs/api/alerts.md): the threshold, and every box stored too long, oldest first.
public sealed record AlertList(int AlertThresholdDays, IReadOnlyList<Box> Boxes);
