# Mobile architecture

Catchlogr.Mobile is the .NET MAUI shell for `Catchlogr.Mobile.Core`, a plain
`net10.0` library. Core owns ViewModels, presentation, configuration validation,
authentication, HTTP clients, and SQLite repositories. It treats account-scoped
SQLite as the offline working store and uses `Catchlogr.Sync` to reconcile data
with the authenticated API.

## Boundaries

The arrows below show runtime calls, not project references. SQLite repositories
and typed API clients are implemented in Core and injected into Sync.

```mermaid
flowchart TD
    Pages["Mobile: MAUI pages and platform adapters"]
    ViewModels["Mobile.Core: ViewModels"]
    Repositories["Mobile.Core: local repositories"]
    SQLite[("Account-scoped SQLite")]
    Sync["Sync: platform-neutral orchestration"]
    Clients["Mobile.Core: authenticated API clients"]
    API["API: authenticated endpoints"]
    Services["Application services and Infrastructure persistence"]
    Database[(PostgreSQL)]
    Pages -->|Bindings and commands| ViewModels
    ViewModels -->|Trip details and editor actions| Binding["AccountBinding checks the opening activation"]
    Binding -->|Local reads and writes| Repositories
    ViewModels -->|Other local reads and writes| Repositories
    ViewModels -->|Capture taps and groups| Taps["Trip queue in the active account"]
    Taps -->|Save in input order| Repositories
    ViewModels -->|Dashboard refresh completes| Visible["Reload current details if the outing and account activation still match"]
    Visible -->|Read updated outing, tallies and catches| Repositories
    Repositories -->|Atomic first trip and catch or tally conversion, and other local writes| SQLite
    Pages -->|Window lifecycle and connectivity adapter| Foreground["Mobile.Core: ForegroundSync"]
    Foreground -->|Foreground and connected| Retry["Mobile.Core: SaveRetry"]
    Repositories -->|Local edit committed| Retry
    Pages -->|Window and Shell lifecycle| Reminder["Mobile.Core: TripReminder"]
    Repositories -->|Local edit or remote trip commit| Session["AccountSession"]
    Session -->|Commit or account change| Reminder
    Reminder -->|Read active plan| SQLite
    Reminder -->|Replace or cancel| Alarm["Device alarm adapter"]
    Reminder -->|Due in foreground| Prompt["TripPrompt"]
    Prompt -->|Check visible outing and activation| Visibility["TripRefresh"]
    Prompt -->|Dialog and navigation if needed| Pages
    Retry -->|After a complete automatic refresh| Visible
    Retry --> Gate["Mobile.Core: account sync lock"]
    ViewModels -->|Request synchronization| Gate
    Gate --> Sync
    Sync -->|Repository abstractions| Repositories
    Sync -->|API abstractions| Clients
    Clients -->|HTTP| API
    API --> Services
    Services --> Database
```

ViewModels also use application services and navigation abstractions. They do
not access SQLite or construct `HttpClient` directly. Core
references Application, Contracts, and Sync, but not Infrastructure. The MAUI
shell references Core; Core and Sync have no MAUI dependencies.

## Local data and account isolation

`LocalDatabase` manages six SQLite tables.

- `FishingTripLocalEntity`
- `CatchLocalEntity`
- `CustomSpeciesLocalEntity`
- `SpeciesPreference`
- `TallyLocalEntity`
- `SyncMetadataEntity`.

See [local metadata](SYNC_STRATEGY.md#local-metadata) for identity and
revision fields. Catches also retain parent
trip identifiers and private-photo synchronization state.

Database files differ by backend configuration. Authentication keys are also
prefixed by backend. Within a backend, the local database and captured photo
paths are isolated by authenticated account. Logout attempts a final sync,
closes the active account database, and clears the session tokens. The account's
offline files remain isolated on the device for the next login.

## Synchronization

Mobile coordinates full runs per account activation. The underlying
`SyncOrchestrator` runs services in dependency order:

1. `FishingTripSyncService` uploads and downloads trips, then retries missing
   server weather for eligible clean trips.
2. `CatchSyncService` reconciles private species and tallies, uploads and downloads catches and synchronizes private
   photos.

A new catch waits when the trip still lacks a server ID. See
[Sync Strategy](SYNC_STRATEGY.md) for reconciliation and failure behavior.

The MAUI window enables [foreground retries](SYNC_STRATEGY.md#triggers).
Trip list and details share the current account’s recovery message. The console
host keeps its explicit sync flow.

## Authentication and HTTP

`AuthenticationService` registers, signs in, refreshes tokens, requests email
confirmation and password-reset messages, and reads the current user.
`SecureTokenStore` keeps access and refresh tokens through `ISecretStorage`;
`MauiSecretStorage` delegates to platform SecureStorage.
Registration and password reset show the server's
[password-policy guidance](IDENTITY_EMAIL.md#password-policy) and recognized policy
errors. Password entry offers visibility controls; the API owns policy enforcement.

`AuthenticationMessageHandler` attaches bearer tokens to protected API calls
and coordinates token refresh. Typed clients implement the abstractions used by
Sync and the location/photo services. The mobile app contains no PostgreSQL,
LocationIQ, Resend, or storage-provider credentials.

## MVVM conventions

ViewModels inherit `BaseViewModel`, use dependency injection, and expose
CommunityToolkit.Mvvm commands and observable properties. Observable properties
must use the AOT-safe partial-property syntax:

```csharp
public partial class ExampleViewModel : BaseViewModel
{
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [RelayCommand]
    private async Task SaveAsync(CancellationToken ct)
    {
        // Call an injected abstraction.
    }
}
```

`Catchlogr.Mobile.Core.csproj` uses `<LangVersion>preview</LangVersion>` for this
source-generator syntax. Field-based `[ObservableProperty] private T _value;`
must not be introduced.

Date/time picker values are converted at the ViewModel boundary only. Stored
entities and API contracts use UTC; pickers show local time:

```csharp
// Load UTC into local pickers.
var local = entity.StartTime.ToLocalTime();
StartDate = local.Date;
StartTimeOfDay = local.TimeOfDay;

// Save local picker values as UTC.
private static DateTime ToUtc(DateTime date, TimeSpan time)
    => DateTime.SpecifyKind(date.Date + time, DateTimeKind.Local).ToUniversalTime();
```

## Navigation

`AppRoutes` centralizes route names and `IAppNavigator` isolates ViewModels from
`Shell.Current` for all ViewModel navigation. `IAppInteraction` handles alerts,
UI dispatch, and external links. The MAUI pages implement `IQueryAttributable`
and forward Shell query values to Core ViewModels; Core contains no Shell
interfaces or attributes. AppShell.xaml defines
login and trip-list Shell content. AppShell.xaml.cs registers relative routes
for registration/check-email/password flows, trip details/add-edit, and catch
add-edit. The catch list is embedded in trip details, not a separate Shell page.

Pages and ViewModels are transient registrations so navigation receives fresh
state. Query parameters carry local integer IDs, never internal database objects.

## Native presentation

[Colors.xaml](../src/Catchlogr.Mobile/Resources/Styles/Colors.xaml) pairs
each role with its Dark variant. Use Canvas behind Surface panels, Ink for
body text, Muted for supporting text and Danger for problems. Primary works
as text on Tint or as a fill with OnPrimary text. AppThemeBinding follows
the system. Keep Android day and night accent resources in step with Primary.

[Styles.xaml](../src/Catchlogr.Mobile/Resources/Styles/Styles.xaml) owns
the shared native controls. Use the platform font with scaling enabled.

| Component | Use |
| --- | --- |
| Heading, Section, Field, Supporting | 24 and 20 for semantic headings, 16 for fields and body, 14 for secondary text |
| Form, Panel | 16-unit page inset, 8 between related controls, 12 inside a grouped tally or conditions panel. Scroll long content and allow labels to wrap. |
| PrimaryAction, default Button, QuietAction | Main action, secondary choice and navigation or cancellation. Pressed buttons shrink briefly. Disabled buttons use Muted on Disabled. |
| CountFish, UndoFish | Minimum 56 units each with the species in the spoken action. Other form controls request at least 48 on both axes. |
| DangerAction, Problem, Success | Name the action, error or result in text. Keep removal separate from quick counting. |

Use persistent field labels and meaningful placeholders. Avoid overriding
editable text with a semantic description on Android. Keep controls in reading
order and supply names for switches and checkboxes. Follow
[MAUI semantics](https://learn.microsoft.com/en-us/dotnet/maui/fundamentals/accessibility?view=net-maui-10.0)
and [Android accessibility guidance](https://developer.android.com/guide/topics/ui/accessibility/apps).
Verify actual sizes and spoken output with the
[device checklist](VALIDATION.md#android-presentation-checks).

## Presentation features

The signed-in Trips dashboard shows **Log catch**, **Start trip** and History.
Start trip opens the native form with an editable name and local start.
Log catch opens the catch form for the active trip. With no open trip, it passes
`firstCatch=1`. The form title is **First catch of a new trip**.
Saving starts a default outing at the catch instant and
inserts both records in one account SQLite transaction. Cancelling leaves
no rows. A failed insert rolls back both records and keeps the draft open.

Opening Trips after sign-in, returning from a form or resuming on the
dashboard opens active details from local storage. The dashboard refresh runs
after local entry. When it finishes, the visible details page rereads the
outing and catches if the local trip ID and account activation still match.
This includes returning from a cancelled catch draft before a recovered
fish reaches SQLite. Refresh completion leaves an open editor, History or
another outing alone. **History** or Back from details returns to the list.
Ending the active outing returns to idle if details are still open. Leaving
details invalidates pending catch confirmations and prevents a late reload
from navigating back over an editor. If a confirmed deletion commits after
leaving details, the app still removes the local photo while the original
account activation remains open.

Trip details and editors keep the activation that opened the page. Signing
out invalidates pending end choices, saves and catch deletion confirmations,
even if the same account signs back in. Reopening details for that same
account starts a fresh load and tally queue. Local writes check the activation
inside the SQLite transaction. Late completions cannot reload details or
navigate back in the next account. A late Shell query cannot open a catch
from another activation. Only the latest trip or catch query populates its form.

The catch form disables other actions during camera capture, photo removal,
Save and Cancel. Saving keeps the selected photo. Cancel discards a new
capture and keeps the original photo. Camera captures use the original account’s
photo directory and discard staged files if that activation closes during copying.

Water, coordinates, notes and catches are optional. History shows the local
start, status and live catch total including zero. Open details for **End trip**
(now) or **End · time unknown**. Edit the actual end date and time to correct it.
Clearing a known end keeps the outing closed.

From the dashboard or **History** on an active trip, open **Filters**.
Enter part of a named water or destination (case insensitive). Missing names
remain eligible when the field is empty. Enter one local trip start date as
`YYYY-MM-DD` or include a last date for an inclusive range. The device's
current time zone determines the displayed start and the filter day, even
for overnight trips and unknown ends. Keep precise spots in private notes.
The place filter searches only the location name.

Use **Choose species** and select an existing result in the
[offline picker](#offline-catch-identification). The selection matches by
catalogue or private identity. Unidentified text stays visible in details.
An empty tally alone cannot match. **Show trips** lists outings satisfying
all selected filters with their whole-trip totals. A single SQLite snapshot
counts remaining quick units and live details, including converted fish once.
Without a species selection, zero-catch outings qualify. Tap a result for
timings and notes. Returning reapplies the filters to refreshed local data.
**Reset** clears all fields. Filters last only for this dashboard and account.
Trip and catch rows provide buttons for opening or editing and for confirmed
deletion alongside the existing tap and swipe gestures. Weather and moon
information follow the detailed catches.

System Back collapses the History species search before closing Filters.
Closing Filters keeps the current criteria. These panels hide the underlying
controls and Shell bar while open. In the tally picker, Back and Cancel dismiss
an idle selection. Neither dismisses the picker during a tally save or private
species creation.
After private creation the picker stays open with the new species selected
or the original search and a retry message. Confirm **Add tally** separately.

On an active trip, **Add tally** beside the trip count opens the shared offline
species picker. Choose a catalogue result or private species and confirm. The
scrollable list shows the total for each prepared species, including zero.
**+** records one quick fish at the instant of the tap. **Add several**
opens a form within the species row. Enter a positive whole number. Leave
timing **Unknown** or choose **Approximate interval** and enter both local
dates and 24-hour times (HH:mm). The end must follow the start. Ambiguous
or nonexistent local times during clock changes require correction. **Add fish**
queues the group once. Only that row's **Add several** is disabled while
the local write is pending. A failed write restores the draft and an unchanged
resubmission reuses the same operation ID. Cancel discards the draft.

To add information to a fish already counted, choose its addition by local
time, interval or unknown timing. The list shows newest first, numbered
with the remaining quantity. **Detail a counted fish** opens the catch form
with the species fixed. Save moves one quick fish into the detail list.
Cancel leaves the count unchanged. Uncertain timing stays visible until
the angler checks **Set an exact time**. When choosing a new exact time,
the angler must avoid skipped or repeated local times during clock changes.
Leaving an existing exact minute unchanged preserves the original UTC instant,
including seconds and fractional seconds.

Editing a saved detail can change
species. Both species totals refresh on return. Deleting a detail removes
that fish without restoring a quick unit. **Log detailed catch** opens a
separate draft that adds one fish, even without a tally.

**−** consumes one fish from the last remaining addition for that species,
regardless of its reported time. A partial group keeps its timing. The Quick count excludes
detailed catches. Minus becomes available as soon as an addition is queued
for that species. Each account activation keeps a per-trip queue across page
changes. History, reopening and ending a trip wait for pending writes. Both
end actions pause new tally input immediately. If the end is cancelled or
rejected before saving, the active trip accepts input again. Leaving
a page cancels its count refresh. Closing the account cancels outstanding
writes. Only committed changes survive process death. When a tap is saved but
the counts fail to load, **Refresh** repeats only the read.
At zero quick fish the tally stays visible and **Remove** becomes available.
It hides the membership. Preparing the same species again restores
its current count. Ended trips show the saved tallies read-only. See
[species tallies](SYNC_STRATEGY.md#species-tallies) for identity and counting.

New and active trips offer an optional local planned end. Uncheck the
reminder and save to remove it. Details show the plan separately from the
actual end. Android 8+ uses an inexact alarm and a generic notification.
On Android 13+ the editor offers **Allow notifications**. Delivery may be
delayed or unavailable. The foreground timer and offline return check read
the active account's SQLite plan independently. **Keep fishing** dismisses
the prompt for this visit. **End trip** uses the current details screen if
this outing is already visible, otherwise it opens details for an explicit choice.
Permission checks and requests run through a host adapter. If unavailable,
the editor hides the permission button and the foreground prompt still works.
Account changes invalidate the pending alarm, notification and prompt actions.
Local edits refresh the reminder. Each committed remote trip transaction
refreshes it for the owning activation before later sync work proceeds.

Saving unrelated edits preserves a plan changed or removed since the form
opened. Conflicting plan edits and changes to the actual end require reopening
the trip. SQLite also checks the trip state inside the save transaction so a
concurrent download cannot lose a committed end or restore a stale plan.

If a previous trip needs attention, **Start trip** offers review or cancellation.
**Log catch** also offers review when only unreviewed outings remain open.
End unwanted outings individually, then use **Keep active** on the remaining
unreviewed trip or end it too. Each choice commits locally, so review can
resume after restart. Tap **Start trip** again to start another outing once all are
closed. See [trip lifecycle](SYNC_STRATEGY.md#trip-lifecycle) for storage and conflicts.

- Fishing-trip details show provider weather and calculated moon phase when present.
- Add/edit trip supports device location and server-proxied LocationIQ search.
- Catch editing supports camera/gallery capture and retains a private local copy.
- Catch photos are downloaded through authenticated API endpoints for offline use.
- Busy, refresh, status, and error state are exposed by ViewModels without blocking
  the UI thread.

### Offline catch identification

From trip details, choose **Log detailed catch** or tap a saved catch. Search the
[embedded Swedish fish catalogue](../catalogue/README.md) in Swedish, English
or scientific names. With search empty, browse all fish by label. Use
**Favourite** or **Unfavourite** beside a catalogue or private fish. Favourites
come first, then other recent selections, then unused choices. Within each
group, the latest explicit selection comes first, even if you undo it or
cancel the catch. Removing a favourite keeps its selection history. Searching
filters all choices, including aliases, before applying the same priorities.
Within equal priority, private matches precede catalogue matches and exact
catalogue terms precede prefixes and substrings. Choose **Show more fish** to
reveal another eight matches or narrow the search.

SQLite activation adds an empty SpeciesPreference table to each account and
backend database. Pins and selection order stay on this device. Existing catch
text does not seed suggestions. If history cannot be read, favourite controls
stay hidden until the catch is reopened. Explicit selections still attempt to
update recency while preserving existing pins, including private fish created
while history is loading.
A failed preference write leaves the selection usable and reports the error.
Choose a result using its scientific name, especially for collisions such as
löja. **Undo selection** restores the previous choice before saving.
To reuse a missing name, type it in search and choose **Save as new private
species**. Use a name containing a visible letter, up to 100 characters after
trimming. Blank Hangul fillers do not count as letters.
The picker immediately saves and selects it offline. Undo or cancelling the
catch leaves the choice available. Search again to reuse it. Private results
show **Private** and a stable reference alongside the name so identical
labels remain distinct. Closing the account clears the picker and disables
saving from a retained catch editor. See [private species sync](SYNC_STRATEGY.md#private-species).

**Catalogue sources** displays the bundled credit without a network request.

If a saved catch is missing or cannot be read, the editor reports that it is
unavailable and leaves **Save** disabled. Use **Cancel** to return and reopen
the catch. A superseded read cannot unlock the current edit.

A search must be cleared or resolved before saving. The separate text field
can record an unidentified catch. It never implicitly selects an identity.
The editor shows the original text after explicit identification and preserves
the stored UTC instant when the displayed date and minute are unchanged,
including during a repeated local hour. See [catch identification in sync](SYNC_STRATEGY.md#catch-identification).

## Composition root

`MauiProgram.cs` loads exactly one embedded environment configuration and resolves
the platform API URL. `AddMobileCore` registers the shared database, repositories,
authentication, HTTP clients, synchronization, and ViewModels. MAUI and DevHost
both call it and supply their own platform adapters. MAUI also registers pages. The host passes its assembly and selected environment to
`AppSettings.Load`, and supplies `FileSystem.AppDataDirectory` as the default
`DatabaseSettings.RootDirectory`. Other hosts must configure a storage root.

`IConnectivityService`, `IDeviceLocationService`, `IPhotoPicker`, and
`ISecretStorage` isolate device APIs. Camera capture and secure-storage calls
remain in MAUI adapters; photo file handling and backend-scoped token logic
remain in Core so their account-isolation tests run on every host. The location
adapter translates MAUI permission/feature exceptions into portable exceptions,
preserving the existing messages displayed by the ViewModel.

See [Mobile Configuration](MOBILE_CONFIGURATION.md) for the environment matrix.

## Key directories

| Responsibility | Directory |
| --- | --- |
| Configuration and URL resolution | `src/Catchlogr.Mobile.Core/Configuration` |
| SQLite implementation and repositories | `src/Catchlogr.Mobile.Core/Data` |
| Cross-platform sync abstractions/entities/services | `src/Catchlogr.Sync` |
| Authentication, API clients, device contracts, and photo file handling | `src/Catchlogr.Mobile.Core/Services` |
| Device, secure storage, Shell, and dialog adapters | `src/Catchlogr.Mobile/Services` |
| Screen state and commands | `src/Catchlogr.Mobile.Core/ViewModels` |
| XAML views | `src/Catchlogr.Mobile/Pages` |
| Weather and moon display formatting | `src/Catchlogr.Mobile.Core/Presentation` |

## Portable development and remaining risks

Mobile logic tests build and run on Linux, macOS, or Windows with the .NET SDK;
no MAUI workload is needed. See [Validation](VALIDATION.md#commands) for commands.
This removes the Windows runner dependency for those tests and lets server-side
agents exercise the same implementation used by the app. No CI speedup is
claimed without runner measurements.

The extraction adds host interfaces and composition wiring that must stay in
step. Portable tests cover session cleanup, backend/account storage separation,
photo file ownership, ViewModel interactions, and configuration selection; they
do not establish XAML binding correctness, Shell query delivery, UI dispatch on
a real device, secure-storage encryption, or camera/GPS behavior. Build and
exercise affected platform flows when changing those adapters. The full solution
still includes MAUI and needs its platform toolchains; build Core or the test
project directly on a server. The console DevHost below exercises the portable pipeline.

For actual Android screen interaction, see
[Android UI testing](ANDROID_UI_TESTING.md).
An agent can inspect native controls, enter text, tap buttons, and capture
screenshots through Appium; the console DevHost does not render these screens.

## Console DevHost

`Catchlogr.Mobile.DevHost` is a plain `net10.0` executable for a local mobile/API
smoke test on Linux, macOS, or Windows. It uses the shared Core registration,
real Identity bearer authentication, temporary SQLite, and the real Sync services.
It does not start Docker, start the API, register accounts, send emails, bypass
confirmation, or apply migrations.

### Run against your local API

1. Follow [local setup](../README.md#local-setup), including the API's development
   configuration and database. `compose.local.yml` supplies **PostgreSQL only**;
   it does not contain an API service. Use a dedicated development database and
   account: a loopback API can still be configured to use a shared database.
2. Start the API separately, for example:

   ```sh
   dotnet run --project src/Catchlogr.Api --launch-profile http
   ```

3. Use an existing account, with email confirmed when required by the local API.
   Run the scenario and answer its email and hidden-password prompts:

   ```sh
   dotnet run --project src/Catchlogr.Mobile.DevHost -- --name "DevHost smoke trip"
   ```

The default API is `http://127.0.0.1:5001/`. To use the HTTPS launch endpoint:

```sh
dotnet run --project src/Catchlogr.Mobile.DevHost -- --api https://localhost:7160 --name "HTTPS smoke trip"
```

Only loopback HTTP/HTTPS origins are accepted; credentials, paths, queries,
fragments, and remote/LAN hosts are rejected. HTTPS uses normal certificate
validation; the host never disables trust checks. HTTP redirects are disabled,
including redirects from login requests.

Automation can supply `CATCHLOGR_DEVHOST_EMAIL` and `CATCHLOGR_DEVHOST_PASSWORD`
through the process environment. Supply secrets through your runner's secret
facility or an interactive prompt, not literal shell commands or command-line
arguments. DevHost never accepts password arguments, prints tokens, enables HTTP
body logging, or persists credentials. `--help` prints usage without connecting.

### Scenario and results

The host logs in with Core's `AuthenticationService`, activates the account's
SQLite database, saves a new trip through `AddEditFishingTripViewModel`, runs
`ISyncOrchestrator`, and reads the trip back through the authenticated API.
Success requires the local record to have a server GUID, be clean, and match the
remote trip name. This catches upload failures that Sync deliberately retains
for retry instead of propagating.

Use an account with no active or unresolved trip. Each successful invocation starts one trip. A generated unique name is used unless `--name`
is supplied. **The server trip remains**, even after local cleanup or a later
failure; a failed or cancelled run can already have uploaded it. Re-running is
not idempotent. Inspect or remove smoke trips through the normal app/API.

The host uses memory-only secret storage and a fresh private temporary directory
for SQLite and any downloaded account files. Normal exit, scenario failure, and
handled cancellation close SQLite, clear tokens, and delete the run's local
files. A forced kill/crash can leave a `Catchlogr.DevHost-*` directory under the
system temp directory; no credentials are written there. Cleanup failures cause
a nonzero exit. Pending local changes are discarded with this disposable session,
unlike the MAUI app's persistent offline storage.

Location is absent by default, so weather enrichment is not required. Add
`--with-location` to capture a fixed synthetic location through the device
adapter; this may invoke the API's configured weather provider. The camera is
unavailable, navigation is a no-op, and UI callbacks execute inline. Unexpected
alerts fail the scenario rather than silently accepting validation errors.

Exit codes: `0` verified upload and local cleanup; `1` API, scenario, or cleanup
failure; `2` invalid arguments or missing credentials; `130` handled cancellation.
Output deliberately omits exception bodies, private paths, and credentials. For
login rejection, check email confirmation and credentials; for HTTP failures,
check API startup, port, database configuration, and HTTPS trust. Local test
coverage is described in [Validation](VALIDATION.md#devhost-validation).

### Gains and risks

- Gains: agents can exercise the mobile-to-API flow without MAUI or an emulator;
  shared registration reduces wiring drift; temporary sessions make smoke runs
  independent of a developer's mobile data.
- Risks: the scenario writes server data and may download existing account data;
  use a dedicated local account/database. Temporary cleanup cannot undo an API
  write. The optional location path can use a live external weather service.
- Limits: console adapters do not verify Shell, XAML, real UI threading, camera,
  GPS, secure-storage encryption, database upgrades, or interruption recovery.
  The isolated API tests use EF InMemory, so PostgreSQL behavior still needs a
  separate disposable local smoke run.
