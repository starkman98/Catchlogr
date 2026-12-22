# Sync strategy

Catchlogr uses offline-first synchronization. User edits are committed
to account-scoped SQLite first. The API and PostgreSQL are the cross-device
system of record once changes synchronize.

## Components and order

`ISyncOrchestrator.SyncAsync` executes:

1. `FishingTripSyncService.SyncAsync`;
2. `CatchSyncService.SyncAsync`.

Trips run first because catches require a parent trip server ID. Both services
live in the platform-neutral `Catchlogr.Sync` project; Mobile supplies SQLite
repositories and authenticated typed API clients through dependency injection.

The diagram shows phase order for a normal full sync. Each entity service
uploads before downloading; the trip service also handles weather retries.
Each download commits separately. Uploads and weather retries can succeed independently.
Mobile refreshes reminders after each committed trip download or saved server
reply, even when subsequent weather, catch or photo requests stall.

```mermaid
flowchart TD
    Edit["User saves an edit"] --> Local["Persist create key and dirty row in account SQLite"]
    Local --> Schedule["Foreground and connected: check pending saves"]
    Wake["Activation, resume or reconnect"] --> Schedule
    Schedule --> Gate
    Trigger["Page refresh or logout preparation"] --> Gate["Wait for the active account and backend sync lock"]
    Gate --> Candidates["Capture eligible existing trip weather-retry candidates"]
    Candidates --> TripUpload["Upload closures and deletions before active trips"]
    TripUpload --> TripDownload["Commit guarded trips and trip cursor together"]
    TripDownload --> Reminder["Refresh the account reminder after a trip commit"]
    Reminder --> Weather["Revalidate candidates and retry missing weather"]
    Weather --> Private["Replay pending private names and merge the account list"]
    Private -.-> Pending
    Private --> Conversion["Check pending parent bounds for exact conversions"]
    Conversion --> Tallies["Upload tally revisions and new details atomically per tally, then merge the snapshot"]
    Tallies -.-> Pending
    Tallies --> Bounds["For each changed catch, check pending parent bounds and widen if needed"]
    Bounds --> Link["Link converted catches by create key before edits, deletion or photo work"]
    Link --> CatchUpload["Upload eligible catches with confirmed species and pending photo changes"]
    Bounds -.-> Pending
    CatchUpload --> CatchDownload["Apply catch batch and cursor together or defer if dependencies are missing"]
    TripUpload -.-> Pending["Failed uploads and later local edits stay pending"]
    CatchUpload -.-> Pending
    CatchDownload -->|Automatic retry with a complete refresh| Reload["Reload matching visible trip from SQLite on the UI thread"]
    Reload --> Check
    CatchDownload -->|Other outcomes| Check["Check pending edits and incomplete species or tally refresh under lock"]
    Check -->|Species or tally refresh incomplete| Warning["Warn that history may be incomplete"]
    Check -->|Retryable work remains| Backoff["Wait up to 30 seconds"]
    Backoff --> Schedule
    Check -->|Rejected edit| Problem["Show recovery action"]
```

## Local metadata

Synchronized trips and catches include the following fields.

| Field | Purpose |
| --- | --- |
| `Id` | Local auto-increment primary key; never sent to the API |
| `ClientCreateId` | Stable GUID per logical create, nullable on older linked records |
| `ServerId` | Server GUID stored as a string; null before first upload |
| `LocalRevision` | Device write counter, independent of server timestamps |
| `LastModifiedUtc` | UTC modification timestamp |
| `IsDirty` | Local work still needs upload |
| `IsDeleted` | Local soft deletion still needs propagation |

`SyncMetadataEntity` stores an independent cursor for `FishingTrip` and `Catch`.
The first download starts at `2000-01-01T00:00:00Z`. Versioned keys
(`FishingTrip:v2` and `Catch:v2`) leave older metadata in place. Each account
and backend starts each stream afresh on upgrade because older cursors could
have passed unapplied rows. The existing tables and pending edits are retained.

## Reconciliation algorithm

Each entity service uploads dirty rows before downloading remote changes.

### Create replay

SQLite assigns a fresh key when a trip or catch is inserted locally. On opening
an older database, activation assigns missing keys to dirty rows without a
server ID in one transaction. Linked rows retain their IDs. The upgrade cannot
identify a server row created by a previous keyless request whose reply was lost.

POST accepts an optional nonempty `clientCreateId`. Missing or null keeps the
legacy create behavior. PostgreSQL enforces uniqueness per account and entity
type. The API uses the authenticated account and checks trip ownership before
looking up a catch. A retry returns the existing resource with HTTP 201,
including after a concurrent insert. Reusing the catch key on a different owned
trip returns 409. Two fish with identical details and different keys stay separate.
Keys live with the records and disappear on hard deletion.

Create and download responses include the key. If a reply is lost, the next
POST can recover the GUID, or a download can match the original SQLite row
by key when no server ID matches. This preserves the local parent and photo
path. A local insert starts at revision one. An edit or soft deletion increments
the revision in a SQLite transaction. Existing dirty rows without a revision
start at two because an earlier request may already have reached the API.
A replay for an edited create links the IDs and leaves the fields pending
for a subsequent PUT. This may require an extra sync even if the first POST
already carried the latest fields.
Deploy the API and migration before relying on replay in the client.

### Catch identification

Apply the CatchSpecies migration and update the API before the client.
The nullable `speciesId` is an accepted source LSID independent of the catch GUID
and the display snapshot in `species`. SQLite activation adds the nullable
columns. Neither upgrade guesses identities. Downgrade drops classification
and `originalSpecies` on PostgreSQL.

POST and PUT resolve newly selected catalogue IDs against the same embedded catalogue as
the picker and store the preferred Swedish or fallback scientific label.
The 100-character limit on `species` applies to the display label.
`originalSpecies` uses PostgreSQL text so an older offline row can retain a
longer name through identification, including on a pending POST. On first
identification by PUT, meaningful offline text takes precedence over an older
server label. A missing, empty or whitespace-only snapshot falls back to the
stored text. Preserve the chosen value verbatim through later corrections.
An unchanged ID retains its saved label even when the catalogue changes.
Omitting both identities on PUT keeps any existing identity and rejects a conflicting
text change. An unrecognized new catalogue ID returns 400. Unidentified catches still
accept free text.

Create replay and revision guards apply to both fields. An upload reply
missing the requested ID leaves work pending. A download missing an established
ID on a clean row defers the batch and cursor. There is no automatic conversion
from legacy text or a retired ID.

### Private species

Apply the PrivateSpecies migration and API update before upgrading clients.
The picker writes an immutable name and generated GUID to the active account
and backend database. The separate nullable catch field `customSpeciesId`
is mutually exclusive with `speciesId`. Existing rows keep their classification.
Downgrading drops private choices and references but leaves catch display text.

Authenticated POST `/api/custom-species` accepts an `id` and `name`. The same
ID and trimmed name replay safely. A different name for that account's ID
returns 409. GET on the collection returns only the account's entries.
GET by `/{id}`, conflicting creates from other accounts and attempts to attach
inaccessible entries on catch POST or PUT return 404. The API resolves the
saved label from the entry. Choosing another identity clears its predecessor
while preserving original text. Names never enter the catalogue.

Before catch upload, retry private creates and merge the full account list.
Only a matching GUID and name confirm a pending choice. Unconfirmed dependencies
defer catch uploads including photo work. A download referencing a missing
choice defers the entire catch batch and cursor. If the private list fails or
a private identity is missing, the trip screens warn that catch history may
be incomplete. The foreground scheduler retries for this activation even with
no dirty rows. A subsequent failed catch download keeps recovery pending until
the private list, tally snapshot and catch batch all succeed.

Each automatic retry that completes these downloads reloads the visible trip
from SQLite before clearing any warning. This includes the first retry after
an offline restart, even if the new activation has never shown a warning.
The captured account activation and trip must still match. If no trip was
visible when the retry began, it can refresh one opened during the fetch.
Leaving the page detaches its reload callback.

Private choices have no cursor,
rename or deletion operation. They remain pending even if the catch is cancelled
and count toward logout preparation.

### Species tallies

Upgrade the API and PostgreSQL before Mobile. Both databases add an empty
membership table. No catch creates a membership implicitly. Each trip can
have one row per accepted catalogue ID or account-owned private GUID. Aliases
resolve in the picker. Each species total counts remaining quick fish plus
live details with that exact identity. Trip totals include every remaining
quick fish and every live detail once, including untallied and unresolved fish.
Removal requires zero quick fish. It leaves detailed catches and photos intact.

SQLite persists the tally GUID and a positive revision before upload. A
membership change, tap or group advances the revision. PUT sends the GUID,
parent trip GUID, one species identity, revision, `removed` flag and ordered
`taps` array. Each operation has a GUID unique within the tally. A single tap
carries an exact UTC `caughtAt` captured before queuing. A grouped addition
has no exact time. Its `batch` stores a positive integer `quantity` and
`precision` of `Unknown` without bounds or `Approximate` with increasing UTC
`fromUtc` and `toUtc` bounds. No midpoint or save time is assigned.
A correction carries only its ID and `undoOf` pointing to the newest remaining
addition by array position, even when times match or run backwards. Replaying
each correction subtracts one unit. The original quantity and bounds stay
in the history. The API validates the entire sequence and
requires the saved history as an unchanged prefix. A single upload can include
several offline operations. The snapshot grows with the number of taps.

A conversion uses `detailOf` to select an available addition, even an older
one. Its operation ID is the catch create key. SQLite inserts the catch,
appends the operation and saves the pending detail together. PUT includes
a transient `details` array matching new conversions by key. The server
checks the caller's trip, species, available quantity and timing, then saves
the tally revision and new catches in one EF transaction. Only new markers
create catches. Retrying a saved prefix cannot recreate a deleted detail.
A timing correction or deletion before acknowledgement revises the queued
draft. A draft marked deleted skips the insert and still consumes its unit.

A matching acknowledgement clears the pending drafts. If overlapping PUTs
conflict, an older snapshot for the same tally can confirm part of the work.
Its operations must exactly match the beginning of the local history.
SQLite records the confirmed tally ID, prefix length and server revision in
the account database. With a pending detail, first confirmation of even an
empty membership advances the dirty revision once. A later server revision
can also unlock a retry at the same length, for example after removal and
recreation. This lets foreground sync resume after a competing create or
update returns 404 or 409. Only confirmed detail markers clear drafts.
Repeated revisions, shorter histories and divergent operations cannot unlock
another retry. On upgrade, a missing count means no known prefix. A known
count without a server revision uses the first matching snapshot at that
length as its baseline without advancing the dirty revision.

Before ordinary catch
updates, sync looks up unlinked conversions in the authenticated catch list
once per pass. It never submits a separate create for them. A lost reply can
also link through catch download. After a confirmed cancellation the usual
delete lookup handles any earlier commit. The tally snapshot and catch
download remain separate. A failed dependent download with conversions
schedules recovery with the incomplete tally warning.

An exact detail uses UTC `caughtAt` and no `timing`. Otherwise `caughtAt`
is null and `timing` carries the group's precision and bounds without a
quantity. Only an explicit exact choice replaces uncertain timing in the
editor. Weather and moon phase remain trip data. Existing exact rows and
photo links stay in place. Both stores add nullable timing JSON. PostgreSQL
requires exactly one timing representation and the application validates
the bounds. Use a conversion-aware client and API together. A server downgrade
requires resolving uncertain rows first because the old column requires an instant.

Both stores keep the history as nullable JSON text to preserve device ticks.
The optional batch object needs no new columns. Exact taps and corrections
omit it to keep old serialized histories unchanged on retry. Upgrade the API
before recording groups and use a group-aware client to read them.
Existing memberships start with no operations. An omitted or null array means
empty and cannot overwrite saved taps. Downgrading drops quick history.
SQLite remembers surplus minus IDs locally so replay cannot consume a later
fish. These commands produce no revision or upload.

The API checks ownership and accepts a delayed upload after the trip ends. Inserting a membership returns
201 with its location. Exact replays and newer revisions return 200 with the
saved representation. Conflicting or older revisions return 409. Both stores
retain the removed row, so a delayed
create cannot bring it back. Permanent trip deletion also deletes its tallies.

After private species reconciliation, uploads wait for a linked trip and any
private dependency. GET returns all the account's rows including removals,
without a cursor. An acknowledgement or matching download clears only the
matching dirty revision. If a trip arrived without its memberships and the
angler prepared the same species, SQLite adopts the existing GUID. A different
desired state stays pending above both revisions. Pending local taps follow
the downloaded operations in that case. Any remaining quick fish keep the
membership visible. A missing parent resets the
trip cursor for replay. An incomplete tally refresh schedules recovery and
keeps a warning visible until the dependent refresh completes. Pending tally
edits also participate in logout preparation.

### Trip lifecycle

Upgrade the API and PostgreSQL before the client. The optional JSON field
`isActive` complements `endTime`. Both stores mark pre-existing known ends
inactive and leave null ends unresolved. Losing the flag on downgrade loses
the distinction between active, unknown and unresolved.

| isActive | endTime | Meaning |
| --- | --- | --- |
| true | null | Active |
| false | UTC instant | Ended at that instant |
| false | null | Ended with unknown time |
| null | null | Needs review |

Optional UTC `plannedEndTime` travels on POST, full PUT and responses.
Omission or null means no plan, including on replacement by older clients.
Existing rows upgrade with null in PostgreSQL and SQLite. An active plan
must follow the start at microsecond precision and may be in the future.
It never bounds catches or changes activity. Closing retains the plan for
history and stops reminders. Downgrading the server drops the plan column.

POST without the flag starts an outing unless it supplies an end. PUT with
neither value retains the previous activity flag. Clearing a known end keeps
the trip inactive. Known ends must follow the start at PostgreSQL microsecond
precision. The API and local store allow at most two minutes of clock skew
ahead of the current UTC time for actual ends. Changed bounds must include
existing exact detailed catches. The chronology checks do not constrain tally tap
instants. Both boundary microseconds are inclusive in SQLite, sync and
the API. A downloaded trip or catch timestamp matching the stored instant
truncated to microseconds retains its original device ticks. Changes to a
different microsecond replace the local value. SQLite rechecks the live parent and catch time in the
catch write transaction. PostgreSQL serializes catch inserts and time edits
with trip corrections on the parent row. At the API's default Read Committed
isolation, triggers recheck both directions and a conflicting write returns 409.

SQLite checks starts in the local write transaction. The server checks for
other active or unresolved trips belonging to the caller. Partial unique
indexes enforce one active trip per account, excluding local soft deletes.
Competing starts return 409, while create-key replay still returns the
original trip. A downloaded active trip that competes with a local active
one appears as **Needs review**. Both rows remain accessible.

### Upload

- Process closures and deletions before active trips. Defer the active upload
  while other eligible trip writes remain pending, including a replay that
  still needs a PUT. Unlinked unresolved creates wait for an explicit decision.
- Trip HTTP 409 remains retryable. Resolving a competing outing or syncing a
  pending catch correction can unblock the next attempt.
- A linked trip can still be dirty when catch uploads begin. Before sending a
  live catch for that trip, read the authenticated server trip. If the catch
  falls outside the server interval, widen it to include both the old and
  corrected intervals, preserving server activity and other fields. This PUT
  never clears the pending local edit. A failed or lost response defers the
  catch and the next attempt reads the bounds again. Once the fish fit, the
  next trip pass can apply the final bounds and start the next outing.

- A live row without `ServerId` is created on the API.
- An existing non-deleted row is updated on the API.
- A deletion with no server ID checks the authenticated collection for its
  create key, including records before the cursor. A failed lookup leaves the
  deletion pending. A matching catch must have the expected parent.
- After remote deletion or confirmed absence, sync removes the local row.
  Removing a trip also removes its local child rows in the same transaction.
- A newly created catch waits until its parent trip has a server ID.
- SQLite compares the response snapshot's revision to the stored row in the
  same transaction as the write. A match accepts server fields, including
  enrichment. A stale response can link missing create IDs without changing
  newer values or clearing pending work. This also covers weather retries.
- Network or timeout failures are logged and leave the row pending for a later sync.

### Download

The API returns unpaged rows strictly newer than `modifiedSince`. After the
initial request the client asks from one microsecond before the stored UTC
maximum, replaying the boundary at PostgreSQL precision. A later arrival with
the same timestamp is included. This cannot detect a change that becomes
visible with a timestamp older than the replay window.

The client matches server IDs or pending create keys, prepares clean inserts
and updates, and downloads optional photo bytes before opening a transaction.
Dirty local edits, deletions and pending photo changes take precedence. SQLite
rechecks revisions and catch parent links during application. Each nonempty
response commits its guarded writes and maximum server timestamp in one
transaction. A cancellation observed before commit or a database error rolls
back that stream. A restart after commit can safely replay the boundary.
Photo cache files are outside SQLite and can outlive a rolled-back batch.

A missing, deleted or conflicting parent defers the catch batch without
advancing its cursor. For a missing trip the client also clears the current
trip cursor so the next refresh can recover even an older parent. If replay
assigns a new local trip ID, a clean catch can relink when its old trip row
is absent and both stored server GUIDs match the response. A pending edit,
photo change or deletion blocks relinking. If an edit wins during download
and leaves the catch orphaned, the catch transaction rolls back for retry.
A persistent conflict or permanently unavailable parent can keep the catch
stream pending until resolved.

Local revisions order writes on one device. They do not compare edits from
multiple devices or provide server-side concurrency control.

## Weather retry

Before uploading trips, trip sync captures eligible clean trips that already have
a server ID and coordinates but no provider-weather sample. After normal upload
and download, it revalidates those candidates and calls:

```http
POST /api/fishing-trips/{id}/weather/retry
```

Capturing candidates before upload avoids retrying a newly uploaded trip during
the same sync. Provider/network failure does not fail the completed reconciliation;
the trip stays eligible next time.

## Private-photo synchronization

Catch photo state includes a private local path, the current server photo URL,
an upload-pending flag, removal intent and an optional old URL pending deletion.
Older rows have no explicit removal flag and retain any pending URL.

- New catches are created first so an upload has a catch server ID.
- Pending files upload to `POST /api/catches/{catchId}/photos`.
- The returned authenticated photo URL is persisted before the catch update so a
  retry can reuse it.
- A delayed upload records the attachment URL against the same file or queues
  the new URL for removal if the user replaced or removed that file. If the
  upload reply was lost, a subsequent catch update can recover the URL to delete.
- Authenticated photo downloads use a cache under the account directory
  partitioned by database filename. Each download stages a unique file,
  then replaces the cached copy only while its original activation is open.
  Reopening the same user starts a new activation. Existing stored paths
  remain readable.
- Only an explicit photo removal requests deletion of the current attachment.
  A stale note-only save preserves any photo cached since the form was read.
- For replacement, old photos are removed after the catch update succeeds.
- For catch deletion, sync removes remote photos before deleting the catch, then
  permanently removes the local row.

## API endpoints used

```http
GET    /api/fishing-trips?modifiedSince=<utc>
POST   /api/fishing-trips
PUT    /api/fishing-trips/{id}
DELETE /api/fishing-trips/{id}

GET    /api/tallies
PUT    /api/tallies/{id}

GET    /api/catches?modifiedSince=<utc>
POST   /api/fishing-trips/{tripId}/catches
PUT    /api/catches/{id}
DELETE /api/catches/{id}

POST   /api/catches/{catchId}/photos
GET    /api/photos/{photoId}
DELETE /api/photos/{photoId}
```

All listed endpoints require bearer authentication and are scoped to the current
user.

## Triggers

MAUI enables pending-save checks while the window is running and Internet
connectivity is available. Activation (including restart), resume, reconnect
and local commits request a check after one second. Requests coalesce. A check
re-reads SQLite inside the account lock and only runs full sync for eligible
work. Stopping the window, losing connectivity or closing the account cancels
automatic work. There is no guarantee of progress while the app is suspended.

After sync, pending trips, catches, tallies, private creations and incomplete tally or private
species refreshes determine whether to retry. Retry delays are 2, 4, 8,
16 and then 30 seconds. Timeouts, HTTP 408, 429 and server errors leave work
eligible. After three incomplete upload checks, the list and details show a
Retry action. Other upload 4xx responses except 401 and trip 409 flag the
specific trip, catch, tally or private creation for review. That revision waits for
an edit or explicit retry while independent rows can proceed. A rejected parent can also block an unlinked catch. If the
trip list cannot reach the server for an explicit Retry, it explains that
the user should retry again when connected. A 401, including during weather
enrichment or private photo caching, or an expired refresh stops sync until
sign-out and sign-in. The existing sign-out warning still protects unsent
work. Both trip screens show problems only. The banner clears after recovery
without a success prompt or per-row pending indicators. Retry state is in memory per activation. The pending rows
themselves survive restart.

Full synchronization also occurs from:

- pull-to-refresh on the trip list;
- automatic trip-list refresh on page appearance;
- refresh on the trip-details page; and
- logout preparation, when pending work exists and connectivity permits.

Mobile serializes full sync and logout preparation per database activation.
Preparation waits for any running refresh before counting pending changes and
checks again after its own sync. Credentials are read under a backend-specific
lock shared with login, refresh and sign-out. Sync checks the token owner before
acquiring a bearer token. Closing or switching accounts invalidates the run and
its queued callers, including when the same account reopens. Requests already
sent can still commit under the original identity.

## Known limitations

- Updates still replace whole records without a conflict UI.
- Deletion recovery requires a key-aware server and a committed record visible
  during lookup. A create still processing on the server after a lost connection
  can commit after an absence check. There are no durable server tombstones.
- Cursors are timestamps rather than opaque server-issued tokens.
- Deletions are permanent after successful propagation; there is no recycle bin.
- The API hard-deletes rows and exposes no deletion tombstones, so a deletion
  made on one client is not currently discoverable by another client that
  already cached the row.
- Upload loops continue past per-record network failures, so a single sync can
  partially succeed.
- There is no general-purpose scheduled background sync service.
