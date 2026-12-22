# Sync strategy

Catchlogr uses explicit, offline-first synchronization. User edits are committed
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
It does not imply an atomic transaction or that every pending row succeeds.

```mermaid
flowchart TD
    Edit["User saves an edit"] --> Local["Persist create key and dirty row in account SQLite"]
    Local --> Trigger["Sync requested: page refresh or logout preparation"]
    Trigger --> Gate["Wait for the active account and backend sync lock"]
    Gate --> Candidates["Capture eligible existing trip weather-retry candidates"]
    Candidates --> TripUpload["Upload dirty trips: create, update or delete"]
    TripUpload --> TripDownload["Match trips by server ID or create key, then store cursor"]
    TripDownload --> Weather["Revalidate candidates and retry missing weather"]
    Weather --> CatchUpload["Upload dirty catches and pending photo changes"]
    CatchUpload --> CatchDownload["Match catches by server ID or create key, reconcile photos, then store cursor"]
    TripUpload -.-> Pending["Failed uploads and later local edits stay pending"]
    CatchUpload -.-> Pending
```

## Local metadata

Every synchronized row includes:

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
The first download starts at `2000-01-01T00:00:00Z`.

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

### Upload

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

- The client calls the entity collection endpoint with `modifiedSince=<cursor>`.
- A missing local row is inserted clean.
- Pending local edits, deletions and photo work survive downloads, even with a slow device clock.
- Otherwise the server response replaces the local synchronized fields.
- When results exist, the cursor advances to the maximum server
  `LastModified` value in that response. It does not advance to the device clock.
- A failed download leaves the cursor unchanged.

Downloaded rows and the cursor are saved separately, without a shared SQLite
transaction. Cancellation can interrupt row application before the cursor write;
atomic reconciliation is not currently guaranteed.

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

Full synchronization currently occurs from:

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
- Row application and cursor advancement are not atomic. Download loops can
  break on cancellation and still attempt to store the response's maximum
  timestamp; a catch with a missing local parent is skipped without excluding
  its timestamp from cursor calculation. Cursor advancement does not prove every
  response row was applied.
- There is no general-purpose scheduled background sync service.
