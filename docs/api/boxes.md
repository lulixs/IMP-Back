# Boxes

Endpoints for finding, opening, creating, editing, and soft-deleting boxes. Restoring and permanently deleting boxes are Master-only and belong to the Deleted Items contract (week 14).

Every endpoint here takes the session token (D-164). Errors use the shared format in [README.md](README.md), and the session token errors listed there can come back from any of them.

"Today" means the date in the store's time zone (Eastern), not UTC, so a box saved at 9 PM is dated that day.

## The box

Every endpoint that returns a box uses this shape.

```json
{
  "id": 6789,
  "category": { "id": 1, "name": "Coats", "symbol": "🧥" },
  "building": { "id": 2, "name": "Processing Center" },
  "shelfLetter": "A",
  "shelfLevel": 2,
  "fullness": "FULL",
  "notes": "Mostly adult sizes. Check zippers before putting out.",
  "isRacked": true,
  "rackedSince": "2026-01-14",
  "daysStored": 299,
  "storedTooLong": true,
  "createdAt": "2025-12-03T14:32:00Z",
  "createdBy": { "id": 1, "name": "Daniel Finkle" },
  "lastUpdatedAt": "2026-10-07T18:05:00Z",
  "lastUpdatedBy": { "id": 4, "name": "Grace Kim" },
  "deletedAt": null,
  "deletedBy": null
}
```

| Field | Type | Meaning |
|---|---|---|
| `id` | int | The box number. Shown as `#6789`, and the QR label holds `IMP-6789` |
| `category` | object | `id`, `name`, and `symbol` (an emoji, or null), the same shape as [categories.md](categories.md) |
| `building` | object | `id` and `name`, the same shape as [buildings.md](buildings.md) |
| `shelfLetter` | string | One to three capital letters, A to Z |
| `shelfLevel` | int | 1, 2, or 3 |
| `fullness` | string | `EMPTY`, `HALF`, or `FULL`. The app shows them as Empty, Half, and Full |
| `notes` | string or null | Free text, null if there are none |
| `isRacked` | bool | False while the box is out of storage |
| `rackedSince` | string | A date with no time, `YYYY-MM-DD`. Storage time and alerts count from it. Kept while the box is unracked |
| `daysStored` | int | Whole days from `rackedSince` to today, worked out by the server |
| `storedTooLong` | bool | True when the box is racked and `daysStored` is at least the alert threshold, the same rule as the dashboard. Always false for an unracked box |
| `createdAt` | string | When the box was saved, in UTC (`...Z`). The app shows it in local time |
| `createdBy` | object | `id` and `name` of the employee who created it |
| `lastUpdatedAt` | string or null | When it was last changed, in UTC. Null if it never has been. Sent back on save (D-174) |
| `lastUpdatedBy` | object or null | `id` and `name` of the employee who last changed it |
| `deletedAt` | string or null | When it was soft-deleted, in UTC. Null for a box that isn't deleted (D-173) |
| `deletedBy` | object or null | `id` and `name` of the employee who soft-deleted it |

Employee names are the current names, so a renamed employee shows their new name.

---

## GET /api/boxes

Search and filter boxes. Used by the Boxes list (wireframe 04).

### Request

All parameters are optional, and they combine. With none, every box is returned.

`GET /api/boxes?search=coat&categoryId=1&racked=true&sort=oldest`

| Parameter | If left out | Meaning |
|---|---|---|
| `search` | No text filter | Digits, with or without `#`, match boxes whose number starts with them, so `67` finds #67, #670, and #6789. Any other text matches category names that contain it, ignoring capital letters (D-172) |
| `categoryId` | All categories | Only boxes in this category |
| `racked` | Racked and unracked | `true` for racked boxes only, `false` for unracked only |
| `sort` | `oldest` | `oldest` or `newest`, by `rackedSince`, with the box number breaking ties (D-171) |

### Success: 200

```json
{ "boxes": [ { "id": 6789, "category": { "id": 1, "name": "Coats", "symbol": "🧥" }, "...": "the box shape above" } ] }
```

| Field | Type | Meaning |
|---|---|---|
| `boxes` | array | Every matching box, in the box shape above, in the order asked for. Empty if nothing matches |

Soft-deleted boxes are never included. There is no paging in Fall, so every match comes back at once (D-171).

### Errors

| Status | When | `error` |
|---|---|---|
| 400 | `categoryId` isn't a number | Category ID must be a number. |
| 400 | `racked` isn't `true` or `false` | Racked must be true or false. |
| 400 | `sort` isn't `oldest` or `newest` | Sort must be oldest or newest. |

---

## GET /api/boxes/{id}

One box. Used by the Box page and by the scanner after it reads `IMP-6789`.

### Success: 200

The box, in the box shape above.

A soft-deleted box is returned too, with `deletedAt` and `deletedBy` filled in (D-173). The app checks `deletedAt` before opening the Box page: if it is set, the scanner shows "Box #6602 was deleted" with who and when (wireframe 05c) instead.

### Errors

| Status | When | `error` |
|---|---|---|
| 404 | No box has this number: it never existed, or it was permanently deleted | This box doesn't exist. |

The scanner shows wireframe 05b ("No box matches this code") on a 404, and on a code that isn't `IMP-` followed by a number, without asking the server.

---

## POST /api/boxes

Creates a box. Used by New Box (wireframe 07). "Save and print label" uses the `id` in the response to print the label.

### Request

```json
{
  "categoryID": 1,
  "buildingID": 2,
  "shelfLetter": "A",
  "shelfLevel": 2,
  "fullness": "FULL",
  "notes": "Mostly adult sizes.",
  "rackedSince": "2026-11-09"
}
```

| Field | Type | Meaning |
|---|---|---|
| `categoryID` | int | Required. An existing category |
| `buildingID` | int | Required. An existing building |
| `shelfLetter` | string | Required. One to three capital letters, A to Z. The app makes the letters capitals before sending |
| `shelfLevel` | int | Required. 1, 2, or 3 |
| `fullness` | string | Required. `EMPTY`, `HALF`, or `FULL` |
| `notes` | string or null | Optional. Trimmed, and blank becomes null |
| `rackedSince` | string | Required. `YYYY-MM-DD`, today or earlier. New Box fills in today, and an earlier date is for a box that was already in storage |

### Success: 201

The new box, in the box shape above.

The server, in one transaction:

- creates the `BOX` row, racked, with `created_by` from the session token and `created_at` now
- writes one audit entry: BOX ADDED, with the label `#6789`

### Errors

| Status | When | `error` |
|---|---|---|
| 400 | A required field is missing, or a value breaks its rule | A sentence naming the field, for example: Shelf letter must be one to three capital letters. |
| 400 | `rackedSince` is after today | The storage date cannot be in the future. |
| 400 | The category or building doesn't exist (deleted while the form was open) | That category no longer exists. Choose another. (or building) |

---

## PUT /api/boxes/{id}

Saves every field of a box at once. Used by Save changes on the Box page, including unracking and re-racking (D-170).

### Request

```json
{
  "categoryID": 1,
  "buildingID": 3,
  "shelfLetter": "C",
  "shelfLevel": 1,
  "fullness": "HALF",
  "notes": "Mostly adult sizes. Check zippers before putting out.",
  "isRacked": true,
  "resetRackedSince": false,
  "lastUpdatedAt": "2026-10-07T18:05:00Z"
}
```

| Field | Type | Meaning |
|---|---|---|
| `categoryID`, `buildingID`, `shelfLetter`, `shelfLevel`, `fullness`, `notes` | | The same rules as `POST /api/boxes`. Send every field, changed or not |
| `isRacked` | bool | Required. False to unrack, true to re-rack or keep racked |
| `resetRackedSince` | bool | Required. Only used when this save re-racks the box: true sets `rackedSince` to today ("Reset to today" in wireframe 06f), false keeps it. Ignored otherwise |
| `lastUpdatedAt` | string or null | Required. Exactly the `lastUpdatedAt` the app got when it loaded the box, null included (D-174) |

`rackedSince` can't be set directly. It changes only through `resetRackedSince`.

### Success: 200

The saved box, in the box shape above. If nothing changed, the box comes back as it was, with no audit entries and no change to `lastUpdatedAt`.

When something changed, the server, in one transaction:

- saves the fields and sets `last_updated_by` from the session token, and `last_updated_at` to now, or to one second after its previous value if that is later, so every save gives the box a new `lastUpdatedAt` (D-212)
- writes one audit entry for each kind of change, with the label `#6789` (D-170):
  - UNRACKED when `isRacked` goes from true to false
  - RACKED when it goes from false to true, with the location and whether the storage timer was reset
  - one EDITED entry listing every other field that changed (D-149)

### Audit details

Every audit entry that has `details` uses one shape, a list of changes (D-149, D-196, D-197):

```json
{"changes": [{"field": "fullness", "from": "HALF", "to": "FULL"}]}
```

- `field` is camelCase, like the rest of the API.
- Only changed fields are listed. A list that would be empty means no entry, or null `details` for RACKED.
- Categories and buildings are stored by name, never id, so entries stay readable after a permanent delete.
- A box's building, shelf letter, and shelf level are one `location` field, written the way the app shows it: `Back Warehouse · Shelf A, Level 2`.
- `notes` can go from or to `null`.

| Action | `details` |
|---|---|
| BOX EDITED | Changes to `category`, `location`, `fullness`, and `notes`. Never `isRacked` or `rackedSince` |
| BOX RACKED | A `location` change if the box moved, and a `rackedSince` change if `resetRackedSince` was true. Null if neither |
| BOX UNRACKED | Null. The box keeps its location while unracked |
| EMPLOYEE EDITED | Changes to `name`, and `pin` with a note and no values |
| MASTER EDITED | Changes to `email`, `alertThresholdDays`, `idleTimeoutMinutes`, `sessionTokenHours`, `deviceTokenDays`, and `defaultTabletTheme`, and `password` with a note and no values |
| CATEGORY EDITED | Changes to `name` and `symbol` |
| ADDED, DELETED, RESTORED, PERMANENTLY_DELETED, ACTIVATED, DEACTIVATED | Null |

A re-rack to a new shelf with the timer reset, plus a fullness change, in one save writes two entries:

```
RACKED:
{"changes": [
  {"field": "location", "from": "Back Warehouse · Shelf A, Level 2", "to": "Storage Trailer · Shelf C, Level 1"},
  {"field": "rackedSince", "from": "2026-03-02", "to": "2026-11-17"}
]}

EDITED:
{"changes": [{"field": "fullness", "from": "HALF", "to": "FULL"}]}
```

A PIN or password change never stores a value or hash:

```json
{"changes": [{"field": "pin", "note": "PIN changed"}]}
```

### Errors

| Status | When | `error` |
|---|---|---|
| 400 | A field is missing, or a value breaks its rule | A sentence naming the field, as for `POST /api/boxes` |
| 400 | The category or building doesn't exist | That category no longer exists. Choose another. (or building) |
| 404 | No box has this number | This box doesn't exist. |
| 404 | The box was soft-deleted | This box was deleted. |
| 409 | The box was saved by anyone since the app loaded it (`lastUpdatedAt` doesn't match) | Someone else changed this box. Reload it and make your change again. |

On 409 the app reloads the box and keeps the person on the Box page. On 404 it goes back to the Boxes list.

---

## DELETE /api/boxes/{id}

Soft-deletes a box. Any employee can do it (Story_29). Used by "Delete box?" on the Box page (wireframe 06e). The box is hidden from search, the dashboard, and alerts until the Master account restores it from Deleted Items.

### Success: 204

No body. The app goes back to the Boxes list.

The server, in one transaction:

- sets `last_updated_at` the way a save does (now, or one second past its previous value if that is later, D-212) and `last_updated_by` from the session token, and sets `deleted_at` and `deleted_by` to the same values, since a soft delete is a change (D-176)
- writes one audit entry: BOX DELETED, with the label `#6789`

### Errors

| Status | When | `error` |
|---|---|---|
| 404 | No box has this number | This box doesn't exist. |
| 404 | The box is already soft-deleted | This box was deleted. |

---

## Two tablets at once

Saves and deletes of the same box take turns: the second one waits until the first is finished, then sees its result.

| What happens at the same moment | Result |
|---|---|
| Two saves | The first saves. The second gets 409, because `lastUpdatedAt` changed |
| Two deletes | The first deletes. The second gets 404 "This box was deleted." |
| A save, then a delete | The box is saved, then deleted |
| A delete, then a save | The box is deleted. The save gets 404 "This box was deleted." |

Reading a box never waits, and changes to different boxes never wait on each other.

`lastUpdatedAt` is stored to the whole second, so two saves within the same second could otherwise leave the same value. Each save therefore moves it at least one second past the previous value (D-212), and every save is caught. When a box is saved several times in a row, its `lastUpdatedAt` can run a few seconds ahead of the real time.
