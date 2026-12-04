# API contracts

Each file in this folder is the contract for one area of the API: the exact JSON each endpoint takes and returns, and its errors. The Flutter app (IMP-Front) codes against these files, and the server builds what they say. If a shape needs to change, change the contract first, then the code on both sides.

| File | Covers |
|---|---|
| [accounts.md](accounts.md) | Listing, adding, editing, deactivating, and reactivating employees (Master mode) |
| [alerts.md](alerts.md) | Boxes stored too long, for the Alerts page and the badge |
| [audit-log.md](audit-log.md) | Reading, searching, and filtering the audit log, newest first, in pages (Master mode) |
| [auth.md](auth.md) | First-time setup, tablets, sign-in and sign-out, Master mode, and the two tokens |
| [boxes.md](boxes.md) | Searching, opening, creating, editing, and soft-deleting boxes |
| [buildings.md](buildings.md) | The building list, and adding and removing buildings (Master mode) |
| [categories.md](categories.md) | The category list, adding and editing categories, and deleting them (Master mode) |
| [dashboard.md](dashboard.md) | `GET /api/dashboard` |
| [deleted-items.md](deleted-items.md) | Listing, restoring, and permanently deleting soft-deleted boxes (Master mode) |
| [devices.md](devices.md) | The Signed-in Devices list (Master mode) |
| [preferences.md](preferences.md) | Each employee's own theme and box number style |
| [settings.md](settings.md) | Reading the alert threshold, idle sign-out, and token lengths, and changing them (Master mode) |

This file holds the rules every contract shares. The health checks (`GET /api/health` and `GET /api/health/database`) are developer tools the app doesn't call, so they're documented in the repo README instead, and their 503 reply isn't in the error shape below.

## JSON

- Request and response bodies are JSON, sent as UTF-8 with `Content-Type: application/json`.
- Field names are camelCase (`alertThresholdDays`). ASP.NET Core writes C# properties this way on its own.
- A field with no value is sent as `null`, not left out, unless the contract says otherwise.

## Tokens

Every request after setup carries one token in the `Authorization: Bearer <token>` header. Which token goes with which endpoint, and what each holds, is in [auth.md](auth.md) (D-163, D-164).

## Errors

Every error, from every endpoint, has the same shape (D-165):

```json
{ "error": "Incorrect PIN. Try again." }
```

| Field | Type | Meaning |
|---|---|---|
| `error` | string | One sentence a person can read, shown as it is on the screen. Ends with a period. Never contains stack traces, SQL, or other server details |
| `code` | string, optional | A fixed word the app acts on. Only sent on the errors below that need the app to leave the current screen (D-168). Left out everywhere else |
| `details` | object, optional | More than the sentence, for the few errors where the app needs it, for example the boxes blocking a delete. Each contract that sends it says what is inside (D-204). Left out everywhere else |
| `traceId` | string, 500 only | An id for the request, also written in the server's log next to the real error, so a reported 500 can be found there. The app ignores it (D-181). Left out on every other status |

### Status codes

| Status | Meaning | Example `error` |
|---|---|---|
| 400 | Bad input: a missing field, a value that breaks a rule, or a body that isn't valid JSON | Enter your 6-digit PIN. |
| 401 | Not signed in, wrong credentials, or a token that is expired or no longer valid | Incorrect email or password. Try again. |
| 403 | Signed in, but the endpoint needs Master mode | Turn on Master mode first. |
| 404 | The thing asked for doesn't exist | This box doesn't exist. |
| 409 | Conflict: a duplicate name, or a delete that is blocked | A tablet with this name already exists. Choose another name. |
| 500 | Something broke on the server | Something went wrong. Please try again later. |

Each contract lists its own errors with their exact sentences. A 500 always uses the sentence above and adds a `traceId`, and the details go to the server's log, never to the app.

### Codes

These can come back from requests that carry a token (`deviceExpired` only with the device token, `sessionEnded` only with the session token). The app's `ApiClient` handles them in one place, before any screen sees the error. Details are in [auth.md](auth.md).

| `code` | Status | What the app does |
|---|---|---|
| `deviceNotSetUp` | 401 | Clear the device token and open the start page, which opens tablet setup, or first-time setup if `GET /api/setup/status` says the store isn't set up (D-213) |
| `deviceExpired` | 401 | Open the Master sign-in screen in sign-back-in mode |
| `deviceRemoved` | 401 | Clear both tokens and open the start page, which opens tablet setup, or first-time setup if `GET /api/setup/status` says the store isn't set up (D-213) |
| `sessionEnded` | 401 | Clear the session token and open employee sign-in |

Only add a new code when the app has to do something other than show the sentence. Add it to this table and to the contract that returns it.

### In the app

`ApiClient` turns every error into an `ApiException`:

1. If the response has a `code` from the table above, handle it there (clear the tokens and open the screen), then still throw it, so the caller stops. Screens ignore an `ApiException` whose `code` is set and show nothing for it.
2. Otherwise, use the `error` sentence as the `ApiException` message, and the screen shows it.
3. If the response isn't JSON, or has no `error` (for example a proxy error page), or there is no response at all (no connection or a timeout), use a fixed sentence such as "Can't reach the server. Check the connection and try again."

### On the server

So every error comes out in this shape, including the ones ASP.NET Core makes on its own:

- Code that hits a known problem throws `ApiError` with a status, a sentence, and an optional code, for example `throw new ApiError(409, "A tablet with this name already exists. Choose another name.")`.
- One exception handler in `Program.cs` turns an `ApiError` into its status and JSON body. Any other exception becomes a 500 with "Something went wrong. Please try again later." and a `traceId`, and the exception is written to the server's log with the same `traceId`. The log goes to the console, and warnings and errors also go to daily files in `Imp.Api/logs/` (D-182).
- The automatic 400 from `[ApiController]` (its `InvalidModelStateResponseFactory`) is replaced, so bad input and unreadable JSON use this shape too.
- Status codes with no body from the framework (for example 404 for an unknown URL or 405 for the wrong method) are given this shape as well, for example with `UseStatusCodePages`.
