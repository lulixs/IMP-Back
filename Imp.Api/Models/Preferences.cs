namespace Imp.Api.Models;

// One employee's display choices, in the JSON shape from docs/api/preferences.md:
// {"theme": "rift", "boxNumberFormat": "short"}. Both values are lowercase.
public sealed record Preferences(string Theme, string BoxNumberFormat);
