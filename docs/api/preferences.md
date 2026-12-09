# Preferences

Endpoints for the signed-in employee's own display choices: the app's theme and how box numbers are written. They are on the Preferences page, opened by tapping the name card at the bottom of the sidebar. Each employee changes only their own, Master mode or not. Every endpoint here takes the session token (D-164), and the employee is the one named in it. Errors use the shared format in [README.md](README.md).

Both values are stored on the employee's row (`EMPLOYEE_ACCOUNT.theme` and `box_number_format`), so they follow the employee to whichever tablet they sign in on. Store-wide settings are in [settings.md](settings.md).

## The preferences

```json
{ "theme": "rift", "boxNumberFormat": "short" }
```

| Field | Type | Meaning |
|---|---|---|
| `theme` | string | `rift`, `nord`, or `core`. Default `rift` |
| `boxNumberFormat` | string | `short` shows box 12 as `#12`. `padded` shows it as `#0012`, with zeros up to four digits (box 12345 stays `#12345`). Default `short`. Only changes how the app shows numbers: printed labels always use `#0012`, and search finds a box either way |

---

## GET /api/preferences

The signed-in employee's preferences. The app calls it after sign-in, and on start-up with a saved session, before it opens the dashboard, so the theme is right before the first page shows.

### Success: 200

The preferences, as above.

### Errors

Only the session token errors in [README.md](README.md).

---

## PUT /api/preferences

Changes the signed-in employee's preferences. The Preferences page saves as soon as a choice is tapped, and sends both values, the unchanged one as it was.

### Request

```json
{ "theme": "rift", "boxNumberFormat": "short" }
```

Both fields are required. Values are lowercase.

### Success: 200

The saved preferences.

No audit entry is written. These are personal display choices that change nothing anyone else sees.

### Errors

| Status | When | `error` |
|---|---|---|
| 400 | `theme` is missing or not `core`, `rift`, or `nord` | Choose a theme. |
| 400 | `boxNumberFormat` is missing or not `short` or `padded` | Choose how box numbers are shown. |
