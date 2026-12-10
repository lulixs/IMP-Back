# IMP-Back

The backend for IMP (Inventory Management Platform). It is a web API built with ASP.NET Core on .NET 10. The Flutter app ([IMP-Front](https://github.com/lulixs/IMP-Front)) calls it over HTTP and gets JSON back.

**Status:** early. The working endpoints are `GET /api/health`, `GET /api/health/database`, `GET /api/dashboard` (the first endpoint that reads real data), first-time setup (`GET /api/setup/status` and `POST /api/setup`), tablet setup (`POST /api/devices` and `POST /api/devices/renew`), employee sign-in and sign-out (`GET /api/employees/active`, `POST /api/sessions`, and `DELETE /api/sessions/current`), Master mode on and off (`POST /api/master-mode` and `DELETE /api/master-mode`), box search, one box, and creating, saving, and soft-deleting a box (`GET /api/boxes`, `GET /api/boxes/{id}`, `POST /api/boxes`, `PUT /api/boxes/{id}`, and `DELETE /api/boxes/{id}`), the category and building lists with their box counts (`GET /api/categories` and `GET /api/buildings`), adding and removing buildings (`POST /api/buildings` and `DELETE /api/buildings/{id}`, Master mode only), adding, editing, and deleting categories (`POST /api/categories`, `PUT /api/categories/{id}`, and `DELETE /api/categories/{id}`, the delete Master mode only), the store settings (`GET /api/settings` and `PUT /api/settings`, the change Master mode only), including the default tablet theme for the screens shown while no one is signed in, which `GET /api/setup/status` also sends with no token, listing, adding, editing, deactivating, and reactivating employees (`GET /api/employees`, `POST /api/employees`, `PUT /api/employees/{id}`, `POST /api/employees/{id}/deactivate`, and `POST /api/employees/{id}/reactivate`, all Master mode only), each employee's own preferences (`GET /api/preferences` and `PUT /api/preferences`), Deleted Items (`GET /api/deleted-boxes` and `POST /api/deleted-boxes/{id}/restore`, both Master mode only), the boxes stored too long (`GET /api/alerts`), the audit log, newest first in pages (`GET /api/audit-log`, Master mode only, without search and filters yet), and Signed-in Devices, every tablet that isn't removed (`GET /api/devices`, Master mode only). The dashboard's JSON shape is in [docs/api/dashboard.md](docs/api/dashboard.md), and it takes the session token (D-164). Everything in [docs/api/auth.md](docs/api/auth.md) is built, including sign-in tokens. `[RequireMasterMode]` is built, and adding and removing buildings are the first endpoints to use it (see [Endpoints that need Master mode](#endpoints-that-need-master-mode)). The MySQL database runs in Docker (see [Database setup](#database-setup)), and the API connects to it (see [Database connection](#database-connection)). Contracts written but not built yet: permanently deleting a box (in [docs/api/deleted-items.md](docs/api/deleted-items.md)). The shared error format in [docs/api/README.md](docs/api/README.md) is built (see [Errors and logging](#errors-and-logging)), including the optional `details` field (`ApiError.Conflict` takes it). `DELETE /api/buildings/{id}` is the first endpoint to send `details`: a blocked delete (409) lists the boxes in the way, and `DELETE /api/categories/{id}` does the same. The audit log helper (`AuditLog.WriteAsync`) is built: it checks each action and target pair against the ERD and writes the entry inside the caller's transaction. Every entry's `details` uses the shape in the Audit details section of [docs/api/boxes.md](docs/api/boxes.md), and the sample audit rows match it. `POST /api/setup` is the first endpoint to use it.

## Who does what

From week 13, each person owns whole features, from the endpoint to the page (D-215). Who owns what is on the team roadmap.

## Setup (once per computer)

1. **Install the .NET 10 SDK.** Any 10.0.x version works.
   - Windows or Mac: download the SDK from https://dotnet.microsoft.com/download
   - Arch Linux: `sudo pacman -S dotnet-sdk aspnet-runtime aspnet-targeting-pack`
   - Check it: `dotnet --list-sdks` should show a 10.0 version.
2. **Install VS Code** with the **C# Dev Kit** extension.
3. **Install Docker,** which runs the database.
   - Windows or Mac: install Docker Desktop from https://www.docker.com/products/docker-desktop/ and leave it open while you work. Windows details are in [db/DOCKER_GUIDE.md](db/DOCKER_GUIDE.md).
   - Arch Linux: `sudo pacman -S docker docker-compose`, then `sudo systemctl enable --now docker` and `sudo usermod -aG docker $USER`. Log out and back in afterward.
   - Check it: `docker ps` should print an empty table, not an error.
4. **Clone the repo:**
   ```
   git clone git@github.com:lulixs/IMP-Back.git
   cd IMP-Back
   ```

## Run it

Start the database first (see [Database setup](#database-setup)) and wait for `(healthy)`. Then, from the repo folder:

```
dotnet run --project Imp.Api
```

Wait for `Now listening on: http://localhost:5000`, then open:

- http://localhost:5000/api/health shows `{"status":"ok"}` if the server is running.
- http://localhost:5000/api/health/database shows `{"database":"ok"}` if the API can reach MySQL
- `GET /api/dashboard` shows the box counts for every category (needs the database running). It takes a session token, so opened straight in a browser it returns 401 with `sessionEnded`. Try it in Swagger after Authorize instead.
- http://localhost:5000/swagger lists every endpoint and lets you send test requests from the browser.
- To call an endpoint that needs a token in Swagger, click **Authorize** and paste a device or session token (without the word `Bearer`), as described in [docs/api/auth.md](docs/api/auth.md).

Stop the server with `Ctrl+C`. After changing code, stop and run it again.

## Project layout

```
IMP-Back/
├── README.md
├── CLAUDE.md                         points Claude Code to this README
├── .gitignore
├── .editorconfig                     C# formatting: opening braces on the same line
├── .vscode/extensions.json           the VS Code extensions to install (C# Dev Kit)
├── global.json                       pins the .NET SDK to 10.0.x
├── deploy.sh                         builds the API and puts it on the live server (see Deploying to the server)
├── IMP-Back.slnx                     the solution file, which lists both projects so dotnet test finds them
├── .claude/                          the prompt-logging hook (see Claude prompt logs)
├── claude_logs/                      prompts sent to Claude Code, written only by the hook
├── db/                               the MySQL database, run with Docker
│   ├── docker-compose.yml            how Docker runs MySQL (port 3307, login imp / imp)
│   ├── schema.sql                    creates the tables, from ERD v2.7
│   ├── sample_data.sql               test data for your computer only
│   ├── clear_data.sql                empties every table, to test first-time setup
│   └── DOCKER_GUIDE.md               step-by-step Docker help for Windows
├── docs/api/                         the JSON each endpoint returns, agreed with the Flutter side
│   ├── README.md                     rules every contract shares: JSON, tokens, and the error format
│   ├── accounts.md                   listing, adding, editing, deactivating, and reactivating employees
│   ├── alerts.md                     boxes stored too long, for the Alerts page and badge
│   ├── audit-log.md                  reading, searching, and filtering the audit log, newest first, in pages
│   ├── auth.md                       first-time setup, tablets, sign-in and sign-out, Master mode
│   ├── boxes.md                      search, open, create, edit, and soft-delete boxes
│   ├── buildings.md                  the building list, adding and removing buildings
│   ├── categories.md                 the category list, adding, editing, and deleting categories
│   ├── dashboard.md                  GET /api/dashboard
│   ├── deleted-items.md              listing, restoring, and permanently deleting soft-deleted boxes
│   ├── devices.md                    the Signed-in Devices list
│   ├── preferences.md                each employee's own theme and box number style
│   └── settings.md                   the alert threshold, idle sign-out, how long tokens last, and the default tablet theme
├── Imp.Api/                          the web API project
│   ├── Program.cs                    startup: registers services and sets up request handling
│   ├── Controllers/                  one class per area, each method handles one URL
│   │   ├── HealthController.cs       GET /api/health and GET /api/health/database
│   │   ├── SetupController.cs        GET /api/setup/status (with the default tablet theme) and POST /api/setup (first-time setup)
│   │   ├── DevicesController.cs      POST /api/devices (set up a tablet), POST /api/devices/renew, and GET /api/devices (Signed-in Devices, Master mode only)
│   │   ├── EmployeesController.cs    GET /api/employees/active (the names on the sign-in screen), and GET, POST, and PUT /api/employees with deactivate and reactivate (Master mode only)
│   │   ├── SessionsController.cs     POST /api/sessions (sign in) and DELETE /api/sessions/current (sign out)
│   │   ├── MasterModeController.cs   POST /api/master-mode (turn on) and DELETE /api/master-mode (turn off)
│   │   ├── DashboardController.cs    GET /api/dashboard
│   │   ├── DeletedBoxesController.cs GET /api/deleted-boxes (the soft-deleted boxes) and POST /api/deleted-boxes/{id}/restore, Master mode only
│   │   ├── BoxController.cs          GET /api/boxes (search), GET /api/boxes/{id} (one box), POST /api/boxes (create), PUT /api/boxes/{id} (save), and DELETE /api/boxes/{id} (soft delete)
│   │   ├── CategoriesController.cs   GET /api/categories (list), POST /api/categories (add), PUT /api/categories/{id} (edit), and DELETE /api/categories/{id} (delete, Master mode only)
│   │   ├── BuildingsController.cs    GET /api/buildings (list), POST /api/buildings (add), and DELETE /api/buildings/{id} (remove), the last two Master mode only
│   │   ├── SettingsController.cs     GET /api/settings (anyone) and PUT /api/settings (Master mode)
│   │   ├── PreferencesController.cs  GET /api/preferences and PUT /api/preferences (the signed-in employee's own)
│   │   ├── AuditLogController.cs     GET /api/audit-log (newest first, in pages, Master mode only)
│   │   └── AlertsController.cs       GET /api/alerts (the boxes stored too long, oldest first)
│   ├── Data/                         database access code
│   │   ├── AuditLog.cs               writes one AUDIT_LOG entry, refusing pairs the ERD doesn't allow
│   │   ├── AuditAction.cs            the nine audit actions, named as in schema.sql
│   │   ├── AuditTarget.cs            the five audit targets, named as in schema.sql
│   │   ├── BoxQuery.cs               the one query that builds the full box shape, shared by every endpoint that returns boxes
│   │   ├── IDbConnectionFactory.cs   what controllers ask for to get a database connection
│   │   ├── MasterAccount.cs          whether the store is set up, checking the Master email and password, and the token lengths
│   │   ├── MySqlConnectionFactory.cs reads the connection string and opens MySQL connections
│   │   └── StoreClock.cs             today's date in the store's time zone (Eastern)
│   ├── Errors/
│   │   └── ApiError.cs               exception that sends a status code and message to the app
│   ├── logs/                         error log files, one per day (not committed)
│   ├── Models/                       C# classes that query results are turned into
│   │   ├── AuditEntry.cs             one audit log entry, passed to AuditLog.WriteAsync
│   │   ├── AuditLogEntry.cs          one entry in the JSON shape from audit-log.md, built from an AuditLogRow
│   │   ├── AuditLogRow.cs            one flat row from the audit log query, one property per column
│   │   ├── DeviceSummary.cs          a tablet's id and name, inside an audit log entry
│   │   ├── DeviceListItem.cs         one tablet in the shape from devices.md, built from a DeviceListRow
│   │   ├── DeviceListRow.cs          one flat row from the Signed-in Devices query, one property per column
│   │   ├── AuthRequests.cs           request bodies for setup, tablet setup, renew, sign-in, and Master mode
│   │   ├── BoxRequests.cs            request bodies for POST /api/boxes and PUT /api/boxes/{id}
│   │   ├── BuildingRequests.cs       request body for POST /api/buildings
│   │   ├── CategoryRequests.cs       request bodies for POST /api/categories and PUT /api/categories/{id}
│   │   ├── SettingsRequests.cs       request bodies for PUT /api/settings and PUT /api/preferences
│   │   ├── StoreSettings.cs          the five store settings, for GET and PUT /api/settings
│   │   ├── Preferences.cs            one employee's theme and box number style
│   │   ├── AlertList.cs              the reply to GET /api/alerts: the threshold and the boxes
│   │   ├── EmployeeSummary.cs        one employee's id and name, for the sign-in screen and inside a box
│   │   ├── EmployeeRecord.cs         one employee in the shape from accounts.md (no PIN hash)
│   │   ├── EmployeeRequests.cs       request bodies for POST /api/employees and PUT /api/employees/{id}
│   │   ├── Box.cs                    a box in the JSON shape from boxes.md, built from a BoxSummary
│   │   ├── BoxSummary.cs             one flat row from the box query, one property per column, and the box id and deleted flag listed in a building or category delete's 409
│   │   ├── CategorySummary.cs        a category's id, name, and symbol, inside a box and as the reply to adding or editing a category
│   │   ├── CategoryListItem.cs       a category with its active and deleted box counts, for GET /api/categories
│   │   ├── BuildingSummary.cs        a building's id and name, inside a box
│   │   ├── BuildingListItem.cs       a building with its active and deleted box counts, for GET /api/buildings
│   │   └── DashboardCategory.cs      one category's row on the dashboard
│   ├── Security/                     PIN and password hashing, and sign-in tokens
│   │   ├── IPasswordHasher.cs        what controllers ask for to hash and check a PIN
│   │   ├── BcryptPasswordHasher.cs   hashes with bcrypt at cost 12 and checks PINs against stored hashes
│   │   ├── TokenService.cs           makes the device token and session token (90 days and 12 hours unless Settings says otherwise)
│   │   ├── TokenClaims.cs            the names inside a token, and the Device and Session policies
│   │   ├── TokenEvents.cs            checks each token against the database and writes the 401 reply
│   │   ├── AuthErrors.cs             the four token error codes and their sentences from auth.md
│   │   ├── RequireMasterModeAttribute.cs  [RequireMasterMode], refuses a request with 403 unless Master mode is on
│   │   └── InputRules.cs             the email, password, PIN, and name rules from auth.md
│   ├── appsettings.json              settings used everywhere
│   ├── appsettings.Development.json  settings used only on your computer (database login, token secret)
│   ├── Properties/launchSettings.json  port 5000, Development mode
│   └── Imp.Api.csproj                .NET version and packages
└── Imp.Api.Tests/                    xUnit tests for Imp.Api
    ├── PasswordHasherTests.cs        tests for BcryptPasswordHasher, using copies of the sample data hashes
    ├── TokenServiceTests.cs          what each token holds, how long it lasts, and which policy accepts it
    ├── InputRulesTests.cs            the email, password, PIN, and name rules
    ├── AuditEntryTests.cs            tests for the AuditEntry class
    ├── AuditLogMatchTests.cs         every action and target pair against the ERD's list
    ├── AuditLogSchemaTests.cs        the enums match schema.sql's ENUM columns (needs the database)
    ├── AuditLogWriteTests.cs         AuditLog.WriteAsync against MySQL (needs the database)
    ├── AuditLogReadTests.cs          GET /api/audit-log: who can call it, newest first, paging, and bad values (needs the database)
    ├── MasterModeControllerTests.cs  POST and DELETE /api/master-mode (needs the database)
    ├── RequireMasterModeAttributeTests.cs  [RequireMasterMode] lets requests through only in Master mode
    ├── BoxJsonTests.cs               Box.FromRow gives the JSON shape in boxes.md (field names, dates, nulls)
    ├── BoxControllerTests.cs         GET /api/boxes/{id} and GET /api/boxes: fields, alerts, search, filters, sort (needs the database)
    ├── BoxCreateTests.cs             POST /api/boxes: every field rule, the reply, notes, and its audit entry (needs the database)
    ├── BoxSaveTests.cs               PUT /api/boxes/{id}: 404s, the 409, rack and unrack, and each audit entry's details (needs the database)
    ├── BoxDeleteTests.cs             DELETE /api/boxes/{id}: the four delete columns, the 404s, and its audit entry (needs the database)
    ├── CategoriesControllerTests.cs  GET /api/categories, including the box counts (needs the database)
    ├── CategoriesWriteTests.cs       POST, PUT, and DELETE /api/categories: the name rules, the 409s, the audit entries, and Master mode for delete (needs the database)
    ├── DeletedBoxesControllerTests.cs GET /api/deleted-boxes: only soft-deleted boxes, who deleted them, the order, and Master mode (needs the database)
    ├── DeletedBoxesRestoreTests.cs   POST /api/deleted-boxes/{id}/restore: the cleared columns, the audit entry, the two 404s, and simultaneous restores (needs the database)
    ├── BuildingsControllerTests.cs   GET /api/buildings, including the box counts (needs the database)
    ├── BuildingsWritesTests.cs       POST and DELETE /api/buildings: the name rules, the 409s, and the audit entries (needs the database)
    ├── EmployeesWriteTests.cs        GET, POST, and PUT /api/employees, deactivate and reactivate: the name and PIN rules, the 409s, signing out everywhere, the audit entries, and Master mode (needs the database)
    ├── SettingsControllerTests.cs    the settings limits, GET and PUT /api/settings with its audit entry, and the default tablet theme in GET /api/setup/status (partly needs the database)
    ├── PreferencesControllerTests.cs the preference values, and GET and PUT /api/preferences (partly needs the database)
    ├── AlertsControllerTests.cs      GET /api/alerts: the threshold day, unracked and deleted boxes left out, and the order (needs the database)
    ├── DevicesListTests.cs           GET /api/devices: who can call it, the fields, removed tablets left out, and the order (needs the database)
    ├── TestDatabase.cs               gives each database test its own employee, tablet, and cleanup
    ├── TestSetup.cs                  runs before any test: turns on the same Dapper setting as Program.cs
    ├── Support/ErdRules.cs           the ERD's table of allowed audit pairs, for the tests
    ├── Support/BoxTestData.cs        makes test categories, buildings, and boxes, and removes them afterward
    └── Imp.Api.Tests.csproj          test packages and a reference to Imp.Api
```

## Running tests

From the repo folder:

```
dotnet test
```

This builds both projects and runs every test in `Imp.Api.Tests/`. Start the database first (see [Database setup](#database-setup)): the audit log tests write to it. If it isn't running, those tests are skipped with a message, not failed, so check the skipped count before a pull request. They are safe to run against your sample data. Each test makes its own employee and tablet with random names and removes everything it added. To run only one class, add a filter, for example `dotnet test --filter PasswordHasherTests`. Test classes run at the same time and share the `CATEGORY` table, so a test that adds categories gives them a random name prefix and counts only its own rows.

The Master mode tests need a Master account in the database, from the sample data or from first-time setup. They read its email from the database and use a fake password check, so they work whichever one you have. If neither exists, they fail with a message saying so.

`TestSetup.cs` turns on Dapper's `MatchNamesWithUnderscores` (see [How the API talks to MySQL](#how-the-api-talks-to-mysql)), because the tests never run `Program.cs`. If you change that line in `Program.cs`, change it in `TestSetup.cs` too.

The hashes in `PasswordHasherTests.cs` are copies of the ones in `db/sample_data.sql`. If the sample PINs or hashes change, update the test file too.

## API contracts

Each endpoint's JSON shape is written in `docs/api/` before the endpoint is built, and the Flutter app (IMP-Front) codes against that file. If a shape needs to change, change the contract file first, then the code on both sides.

## How a request works

1. The app sends a request, for example `GET /api/health`.
2. ASP.NET Core matches the URL against the `[Route]` and `[HttpGet]` attributes on the controllers. URLs are not file paths.
3. The matching method runs and returns a result, for example `Ok(...)` for status 200.
4. ASP.NET Core turns the result into JSON and sends it back.

To add an endpoint, add a method to a controller (or a new class in `Controllers/` whose name ends in `Controller`). It shows up in Swagger automatically.

Write a number in a URL as `{id:int}`, not `{id}`, for example `[HttpGet("{id:int}")]`. Then `/api/boxes/abc` never reaches the method and gets the framework's 404, "This address doesn't exist on the server.", instead of a 400 that talks about the request body.

## Endpoints that change a row

Read the row with `SELECT ... FOR UPDATE` inside the transaction, before checking it and changing it:

```csharp
await using var transaction = await connection.BeginTransactionAsync(ct);
var box = await connection.QuerySingleOrDefaultAsync<BoxSummary>(new CommandDefinition(
    "SELECT * FROM BOX WHERE id = @id FOR UPDATE", new { id }, transaction, cancellationToken: ct));
```

- `FOR UPDATE` locks the row until the transaction commits or rolls back. Another request that locks the same row waits, then reads the row as the first one left it. Without it, two requests can both pass a check (such as the `lastUpdatedAt` match) and the second silently overwrites the first.
- Plain reads (GET endpoints) don't lock and never wait.
- When the query joins other tables, add `OF` with the alias of the table being changed (`FOR UPDATE OF b`), so the joined rows (a category, a building) aren't locked too.
- `PUT /api/boxes/{id}` and `DELETE /api/boxes/{id}` in `BoxController.cs` do this. Their simultaneous-request tests in `BoxSaveTests.cs` and `BoxDeleteTests.cs` fail if the lock is removed.
- `PUT /api/categories/{id}` and `DELETE /api/categories/{id}` in `CategoriesController.cs` lock the category row the same way. During a delete, no box can be added to the category until it finishes, so the check for boxes still using it can't go stale.
- If the endpoint sets `last_updated_at` and a later save compares it (D-174), set it with `GREATEST(UTC_TIMESTAMP(), COALESCE(last_updated_at + INTERVAL 1 SECOND, UTC_TIMESTAMP()))`, as `PUT /api/boxes/{id}` and `DELETE /api/boxes/{id}` do. The column holds whole seconds, so plain `UTC_TIMESTAMP()` could give two saves in the same second the same value, and the second would slip past the 409 check (D-212).
- The app-visible result is in the contract, for example Two tablets at once in [docs/api/boxes.md](docs/api/boxes.md).

## Endpoints that need Master mode

Put `[RequireMasterMode]` (`Imp.Api/Security/RequireMasterModeAttribute.cs`) on an endpoint, or on a whole controller, that only works in Master mode:

```csharp
[HttpDelete("{id:int}")]
[RequireMasterMode]
public async Task<IActionResult> Remove(int id, CancellationToken ct) { ... }
```

- It reads `DEVICE.is_elevated` for the tablet in the session token on every request, since Master mode can be turned off at any time. It never puts Master mode in the token.
- If Master mode is off, the request stops with 403 and "Turn on Master mode first." (from [docs/api/README.md](docs/api/README.md)), and the endpoint never runs.
- It needs the session token, so the controller must also have `[Authorize(Policy = AuthPolicies.Session)]`. Without it, every request is refused with `sessionEnded`.
- The endpoint's contract should list the 403 under its errors.
- `CategoriesWriteTests.cs` sends `DELETE /api/categories/{id}` through the attribute on that method, so removing the attribute fails a test.

## Errors and logging

Every error leaves the API in the shared JSON shape from [docs/api/README.md](docs/api/README.md), and every error is written to the log.

### Sending an error from your code

To report a problem the caller should know about, throw an `ApiError` (`Imp.Api/Errors/ApiError.cs`):

```csharp
throw ApiError.NotFound("This box doesn't exist.");                                  // 404
throw ApiError.BadRequest("Enter a shelf level from 1 to 3.");                       // 400
throw ApiError.Unauthorized("Your session has ended. Sign in again.", "sessionEnded"); // 401 with a code
throw ApiError.Conflict("Boxes still use this category. ...",
    details: new { boxes = blocking });                                              // 409 with details
throw new ApiError(422, "...");                                                      // any other status
```

Shortcuts exist for 400, 401, 403, 404, and 409. The caller gets that status and `{"error": "..."}`, plus `"code"` and `"details"` only when they are passed (only `Conflict` takes `details` for now). `details` is written to JSON with the same camelCase names as the rest of the API, and its contents come from the endpoint's contract. Copy the sentence and code exactly from the endpoint's contract. **The message is sent to the app, so never put secrets, SQL, or table names in it.** Throw `ApiError` rather than returning `NotFound()` or `BadRequest()` with no body, which would get a general sentence instead of the contract's.

### Everything else

- **Any other exception** (a database error, a bug) returns 500 with `{"error": "Something went wrong. Please try again later.", "traceId": "..."}`. The real error is never sent to the app. To find it, search the log for the `traceId`.
- **Bad request bodies** (unreadable JSON, wrong shape, missing body, or a number sent as a string like `"2"`) return 400 with "The request body is invalid.", set by `InvalidModelStateResponseFactory` in `Program.cs`.
- **Errors the framework makes with no body,** such as 404 for an unknown URL or 405 for the wrong method, get the same JSON shape from `UseStatusCodePages` in `Program.cs`.
- If the caller disconnects mid-request, nothing is logged as an error.

### Where the logs are

| Where | What it contains |
|---|---|
| The terminal running `dotnet run` | Everything (information, warnings, and errors) |
| `Imp.Api/logs/imp-YYYYMMDD.log` | Warnings and errors only, with full exception details |

- One file per day, and the 30 most recent days are kept (D-182).
- An `ApiError` below 500 is logged as a warning. Status 500 and above, and any other exception, are logged as errors.
- Each entry has the request method, path, status code, and `traceId`, followed by the exception and its stack trace.
- `*.log` is in `.gitignore`. **Never commit log files or put them on a public web path,** because they contain internal details such as SQL and table names.
- On the real server, the account running the API needs permission to write to `Imp.Api/logs/`.

### How it is built

- The error handler is the first `app.Use(...)` block in `Program.cs`. It must stay first so it catches errors from everything after it.
- Logging uses [Serilog](https://serilog.net/) (the `Serilog.AspNetCore` package), set up at the top of `Program.cs`.

## Calling the API from the Flutter app

Use the address that matches where the app is running:

| App running on | Backend address |
|---|---|
| Chrome | `http://localhost:5000` |
| Android emulator | `http://10.0.2.2:5000` |
| A real tablet on the same Wi-Fi | `http://<this computer's IP>:5000` (also change `localhost` to `0.0.0.0` in `launchSettings.json`) |
| An Android phone plugged in by USB | `http://localhost:5000`, after running `adb reverse tcp:5000 tcp:5000` |

The app chooses the address when it starts, with `--dart-define=API_BASE_URL=...` (D-158). The commands are in IMP-Front's README.

**Plain HTTP works on Android.** The app uses Dart's `http` package, which doesn't go through Android's block on plain HTTP, so no `usesCleartextTraffic` setting is needed. The release build uses HTTPS.

**Chrome (CORS):** a web page can only call the API if the API allows that page's address. In Development mode (`dotnet run`) every address is allowed, so `flutter run -d chrome` works. Outside Development (the live server, or Production mode on your laptop), only the addresses in `Cors:AllowedOrigins` are allowed, with GET, POST, PUT, and DELETE and the `Authorization` and `Content-Type` headers. The Android app isn't a web page, so it doesn't need this.

### Chrome against the live server

Run Chrome on a fixed port, so its address doesn't change between runs:

```
flutter run -d chrome --web-port 8080 --dart-define=API_BASE_URL=http://<server address>
```

On the server, allow that address with an environment variable. For more addresses, add `Cors__AllowedOrigins__1`, `Cors__AllowedOrigins__2`, and so on:

```
Cors__AllowedOrigins__0=http://localhost:8080
```

The address must match exactly: `http` or `https`, the host, and the port, with no slash at the end. With no addresses set, no web page can call the API outside Development.

To check it on your laptop, run the API in Production mode. `appsettings.Development.json` isn't read then, so pass the connection string and the secret too:

```
ASPNETCORE_ENVIRONMENT=Production ASPNETCORE_URLS=http://localhost:5000 \
ConnectionStrings__IMP="Server=localhost;Port=3307;Database=IMP;User=imp;Password=imp" \
Jwt__Secret="<the Secret from appsettings.Development.json>" \
Cors__AllowedOrigins__0=http://localhost:8080 \
dotnet run --project Imp.Api --no-launch-profile
```

Chrome on port 8080 works. Chrome on any other port, such as 8081, is refused: the browser blocks the reply and the app says it can't reach the server. Swagger is off in Production mode.

## Database connection

The connection details live in `Imp.Api/appsettings.Development.json` under the name `IMP`:

```json
"ConnectionStrings": {
  "IMP": "Server=localhost;Port=3307;Database=IMP;User=imp;Password=imp"
}
```

- These match the MySQL container in `db/docker-compose.yml`. If you change the port or login there, change them here too.
- C# code reads it with `builder.Configuration.GetConnectionString("IMP")`. Never write the login into the code itself.
- These values only work against the MySQL container on your own computer, so committing them is fine.
- **Never commit the real server's password.** On the server, the connection string is set with an environment variable named `ConnectionStrings__IMP`, and this file is not used.
- The same file holds `Jwt:Secret`, which signs sign-in tokens on your computer. It is for development only, so committing it is fine. The live server sets its own secret as the `Jwt__Secret` environment variable, at least 32 characters (`openssl rand -base64 48` makes one), and the API refuses to start without it.

### How the API talks to MySQL

- **Libraries:** [MySqlConnector](https://mysqlconnector.net/) opens the connection to MySQL, and [Dapper](https://github.com/DapperLib/Dapper) runs SQL and turns the rows into C# objects. We chose MySqlConnector over Oracle's `MySql.Data` because it has proper async support. Both are listed in `Imp.Api.csproj` and install by themselves on the first `dotnet run` or `dotnet restore`.
- **Connection factory:** `Program.cs` reads the `IMP` connection string once at startup and registers a `MySqlConnectionFactory`. If the string is missing, the API refuses to start and says why. The factory also sets a 5 second connection timeout, so a stopped database fails quickly instead of hanging.
- **Using it in a controller:** ask for `IDbConnectionFactory` in the constructor, open a connection, and run a query with Dapper:

  ```csharp
  await using var connection = await _db.OpenConnectionAsync(cancellationToken);
  var boxes = await connection.QueryAsync<Box>("SELECT * FROM BOX LIMIT 5");
  ```

  `await using` closes the connection when the method ends. Always pass values as parameters (`new { id }` with `@id` in the SQL) and never build SQL by joining strings, so users cannot inject SQL.
- **Column names:** `Program.cs` turns on Dapper's `MatchNamesWithUnderscores`, so a snake_case column such as `alert_threshold_days` fills a PascalCase property such as `AlertThresholdDays`. ASP.NET Core then writes properties to JSON in camelCase (`alertThresholdDays`).

### Database health check

`GET /api/health/database` opens a connection and runs `SELECT 1`.

| Situation | Status | Body |
|---|---|---|
| MySQL container running and login works | 200 | `{"database":"ok"}` |
| Container stopped, wrong port, wrong login, or no answer within 5 seconds | 503 | `{"database":"error"}` |

The reason for a failure is written to the API's console output (not sent to the caller). To try it:

```
cd db
docker compose stop     # then open /api/health/database: shows "error"
docker compose start    # wait for (healthy), then reload: shows "ok"
```

## Database setup

MySQL runs in a Docker container, so everyone gets the same version, tables, and test data. Install Docker first (see Setup). Run every command below from the `db/` folder.

### Start it

```
cd db
docker compose up -d
docker compose ps
```

The first start downloads MySQL and loads the tables and sample data, which takes about a minute. Wait until `docker compose ps` shows `(healthy)` before running the API.

### Look inside

Open a MySQL prompt in the container:

```
docker exec -it imp-mysql mysql --default-character-set=utf8mb4 -uimp -pimp IMP
```

Try `SHOW TABLES;` or `SELECT * FROM BOX LIMIT 5;`, and type `exit` to leave. Without `--default-character-set=utf8mb4`, category emoji show as `?`, but they are stored correctly.

To use a program such as DBeaver or MySQL Workbench instead, connect to host `localhost`, port `3307`, database `IMP`, user `imp`, password `imp`.

### Stop, start, and reset

| What you want | Command |
|---|---|
| Stop it (keeps the data) | `docker compose stop` |
| Start it again | `docker compose start` |
| Reset to fresh tables and sample data (deletes everything) | `docker compose down -v` then `docker compose up -d` |
| Empty every table, to test first-time setup (run from the repo folder) | `docker exec -i imp-mysql mysql -uimp -pimp IMP < db/clear_data.sql` |
| See errors | `docker compose logs db` |

In PowerShell, `<` doesn't work, so empty it with `Get-Content db/clear_data.sql | docker exec -i imp-mysql mysql -uimp -pimp IMP` instead. To get the sample data back afterward, reset.

The `.sql` files only run when the database is empty. After pulling changes to `schema.sql` or `sample_data.sql`, reset to see them.

### Files

| File | What it does | Runs on |
|---|---|---|
| `schema.sql` | Creates the `IMP` database and its 7 tables, following ERD v2.7 | Your computer and the real server |
| `sample_data.sql` | Clears the tables and fills them with test data | Your computer only, never the real server |
| `clear_data.sql` | Empties every table (the same lines as the top of `sample_data.sql`), so the API starts at first-time setup | Your computer only, never the real server |
| `docker-compose.yml` | Runs MySQL 8.0 on port 3307 and loads `schema.sql` and `sample_data.sql` on first start | Your computer only |

Keep the table scripts and the sample data in separate files, so `schema.sql` can be run on the real server without the test data. Port 3307 is used instead of the usual 3306, so it does not clash with a MySQL already installed on your computer.

### Test logins

The sample data comes with these accounts. PINs and passwords are stored as bcrypt hashes, never as plain text. New hashes use cost 12 (D-162). Pass it explicitly, for example `BCrypt.Net.BCrypt.HashPassword(pin, 12)`, because BCrypt.Net-Next uses 11 when no cost is given. The hashes in `sample_data.sql` were regenerated at cost 12 to match.

| Account | Sign in with | Notes |
|---|---|---|
| Daniel Finkle | PIN 111111 | |
| Thomas Anos | PIN 222222 | |
| Maria Lopez | PIN 333333 | |
| Grace Kim | PIN 444444 | |
| Ben Carter | PIN 555555 | Deactivated, so sign-in should fail |
| Sam Ortiz | PIN 666666 | Has never signed in |
| Master account | master@example.com, password master123 | |

These only exist on your own computer. The real server gets its own accounts.

### What the sample data covers

The sample data has 20 boxes across 4 buildings and 9 categories, with all three fullness levels, shelf letters of 1 to 3 letters, and shelf levels 1 to 3. It includes boxes past the 180-day alert threshold, unracked boxes, soft-deleted boxes, a building and a category with no boxes (to test deleting them), and an audit log with an entry for every kind of change the ERD allows.

## HTTP now, HTTPS later

The API runs on plain HTTP while we develop on our own computers (decision D-136). Before the beta, the real server will use HTTPS through Nginx, which sits in front of the API on the server and handles the encryption. The API itself stays on HTTP behind Nginx, so **do not add HTTPS redirects or certificates to this project.** The Flutter app's address will change to an `https://` address at that point.

## Deploying to the server

Luke deploys the backend to the live server (D-153). The server's address isn't written in this repo, because the repo is public. Luke posts it in the team chat, and the commands here use the SSH name `imp-server` instead.

### Once per computer

Luke adds your SSH key to the server. Then add this to `~/.ssh/config`, with the address from the team chat:

```
Host imp-server
    HostName <server address>
    User ubuntu
```

`ssh imp-server` should now sign you in.

### On the server

| What | Where |
|---|---|
| The API | the `imp-api` systemd service, running from `/opt/imp/api` |
| Its settings (`ConnectionStrings__IMP`, `Jwt__Secret`, `ASPNETCORE_URLS`, `Cors__AllowedOrigins__0`) | `/etc/imp/imp.env`, never in git |
| Its log files | `/opt/imp/api/logs/`, kept by every deploy |
| MySQL 8 | installed on the server, not in Docker. Open it with `sudo mysql IMP` |

There is no .NET installed on the server. The API is published self-contained, with the .NET runtime bundled in (D-252).

### 1. Change the database first, if needed

`schema.sql` only creates tables that are missing, so a change to an existing table is made by hand, before deploying the code that needs it. Back up first, then run the change:

```
ssh imp-server
sudo mysqldump IMP > ~/IMP-before-$(date +%F).sql
sudo mysql IMP -e "ALTER TABLE ..."
```

Skip this when no table changed.

### 2. Deploy

From the repo folder, on `main`, with the local database running:

```
./deploy.sh
```

It stops unless `main` is clean and matches GitHub. Then it runs `dotnet test`, builds the API for Linux (`dotnet publish -r linux-x64 --self-contained`), copies it to `/opt/imp/api` (removing old files but keeping `logs/`), restarts `imp-api`, and waits for `/api/health/database` to answer. It ends with `{"database":"ok"}` and `Deployed <commit> to imp-server.`

If it ends with "The API did not answer", read why with:

```
ssh imp-server "sudo journalctl -u imp-api -n 50 --no-pager"
```

### Backups

Every night at 03:00 UTC, root's crontab runs `/usr/local/bin/imp-backup.sh`, which dumps the `IMP` database to `/var/backups/imp/IMP-YYYY-MM-DD.sql.gz` and deletes dumps older than 14 days (D-253). Root signs in to MySQL through the system account, so no password is stored for it. To see the dumps:

```
ssh imp-server "sudo ls -la /var/backups/imp"
```

The dumps are on the server's own disk, so they cover bad data but not losing the server. Only Lightsail snapshots cover that (D-177).

### Keeping .NET up to date

The server runs the .NET version of the laptop that deployed it. .NET security fixes only reach the server through a deploy, so update the .NET SDK and redeploy about once a month, even when nothing else changed.

## Common problems

| Problem | Fix |
|---|---|
| `Specify a project or solution file` | Add `--project Imp.Api` to the command, or run it inside `Imp.Api/`. |
| `NETSDK1226: Prune Package data not found` (Arch Linux) | Install `aspnet-runtime` and `aspnet-targeting-pack` (see Setup). |
| `address already in use` on port 5000 (Mac) | Turn off AirPlay Receiver in System Settings, General, AirDrop & Handoff. |
| Flutter in Chrome shows a CORS error | In Development mode (`dotnet run`) every address is allowed. Outside it, check that Chrome's exact address, such as `http://localhost:8080`, is in `Cors__AllowedOrigins__0`, and that Chrome was started with `--web-port` (see [Chrome against the live server](#chrome-against-the-live-server)). |
| Android app cannot reach the API | On the emulator, start the app with `--dart-define=API_BASE_URL=http://10.0.2.2:5000`. On a real device, see the address table above. |

## Claude prompt logs

Every prompt sent to Claude Code in this repo is saved word for word, with a timestamp, in `claude_logs/`, with a folder for each person (named from your git `user.name`) and one markdown file per session, named by date and session. A hook does the logging: `.claude/settings.json` runs `.claude/hooks/log_prompt.py` each time a prompt is sent, so it needs Python 3 (`python3` or `python` on your PATH). Commit the log files along with your other changes. Nobody edits or deletes them, Claude included, and Claude doesn't read them for context.

## Writing style

In comments, docs, and this README: no semicolons between list items, no em dashes, and write "tablet" rather than the device's brand name.
