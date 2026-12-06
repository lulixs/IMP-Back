# Settings

Endpoints for the store-wide settings: the alert threshold, idle sign-out, and how long session and device tokens last. They are shown on the Settings page, opened by tapping the name card at the bottom of the sidebar. Every signed-in employee can see them, and only Master mode can change them. Every endpoint here takes the session token (D-164). Errors use the shared format in [README.md](README.md).

All four values are stored on the Master account row (`MASTER_ACCOUNT.alert_threshold_days`, `idle_timeout_minutes`, `session_token_hours`, and `device_token_days`) and apply to every tablet. Changing the Master email or password isn't here: it moves to Spring 2027 (D-209). Each employee's own theme and box number style are in [preferences.md](preferences.md).

## The settings

```json
{ "alertThresholdDays": 180, "idleTimeoutMinutes": 5, "sessionTokenHours": 12, "deviceTokenDays": 90 }
```

| Field | Type | Meaning |
|---|---|---|
| `alertThresholdDays` | int | The number of days a racked box can stay in storage, counted from its `rackedSince`, before it raises a storage alert (D-131). 1 to 365. Default 180 |
| `idleTimeoutMinutes` | int | How long a tablet can go untouched before the employee is signed out and the tablet returns to the PIN screen (D-152). 1 to 60. Default 5 |
| `sessionTokenHours` | int | How long a session token lasts after an employee signs in, before they have to sign in again. 1 to 24. Default 12 |
| `deviceTokenDays` | int | How long a tablet stays approved after it is set up or signed back in, before the Master account has to sign it back in. 1 to 365. Default 90 |

Thrift on Purpose chose the 180-day alert threshold (D-222). The other three defaults are placeholders until Thrift on Purpose chooses the numbers (deferred item 4).

---

## GET /api/settings

The current settings. Any signed-in employee can call it (D-208), because every tablet needs `idleTimeoutMinutes` to run its idle timer, and the Settings page shows all four values to everyone, read-only while Master mode is off. Today the app calls it when the Settings page opens. Once the idle timer is built, it will also call it after sign-in.

### Success: 200

The settings, as above.

### Errors

Only the session token errors in [README.md](README.md).

---

## PUT /api/settings

Changes the settings. Master mode only (`[RequireMasterMode]`). The Settings page has one Save button for all four, and the app sends every value, the unchanged ones as they were.

### Request

```json
{ "alertThresholdDays": 200, "idleTimeoutMinutes": 5, "sessionTokenHours": 12, "deviceTokenDays": 90 }
```

All four fields are required.

### Success: 200

The saved settings. If nothing changed, they come back as they were, with no audit entry.

When something changed, the server, in one transaction:

- saves the values
- writes one audit entry: MASTER EDITED, with the label `Master account`, and `details` listing the changes to `alertThresholdDays`, `idleTimeoutMinutes`, `sessionTokenHours`, and `deviceTokenDays` (D-197)

When each change takes effect:

- A new alert threshold applies at once: the dashboard, box pages, search, and alerts all read it on every request.
- A new idle timeout reaches each tablet the next time it calls `GET /api/settings`.
- A new session or device token length applies to tokens made after the change, at the next sign-in, tablet setup, or tablet sign-back-in. Tokens already handed out keep the `exp` they were made with.

### Errors

Master mode is checked first. Then the fields are checked in this order, and the first problem found is the one sent.

| Status | When | `error` |
|---|---|---|
| 403 | Master mode is off | Turn on Master mode first. |
| 400 | `alertThresholdDays` is missing or not 1 to 365 | The alert threshold must be 1 to 365 days. |
| 400 | `idleTimeoutMinutes` is missing or not 1 to 60 | Idle sign-out must be 1 to 60 minutes. |
| 400 | `sessionTokenHours` is missing or not 1 to 24 | Session length must be 1 to 24 hours. |
| 400 | `deviceTokenDays` is missing or not 1 to 365 | Tablet sign-in must be 1 to 365 days. |
