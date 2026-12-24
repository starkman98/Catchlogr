# Validation

Choose checks by the affected behavior. Run from the repository root. Avoid a
whole-solution build for a focused change: it can require unrelated MAUI workloads.
The documentation script runs in Windows PowerShell 5.1 or PowerShell 7; CI uses
PowerShell 7. Invoke it directly from either PowerShell without installing tools.

For offline fish data, follow the [catalogue regeneration and acceptance checks](../catalogue/README.md#rebuild-and-check).

## Select checks from changed files

```powershell
# Preview local staged, unstaged, and untracked changes; runs no checks
./scripts/validate-change.ps1

# Also include committed changes since the merge base with an existing ref
./scripts/validate-change.ps1 -BaseRef origin/dev

# Execute the selected automated checks
./scripts/validate-change.ps1 -Run
./scripts/validate-change.ps1 -BaseRef origin/dev -Run

# Check the helper itself without installing a test framework
./scripts/tests/validate-change.tests.ps1
```

The helper works from any working directory: its default repository is the one
containing the script. `-RepositoryRoot` can select another checkout or one of
its subdirectories. It does not fetch refs. An invalid base or missing merge base
fails explicitly. Without BaseRef, a clean working tree selects no checks even
if the branch contains commits; use BaseRef when validating a whole branch.

## Explicit validation profiles and environment diagnostics

`Changed` is the default profile described above. `Backend` adds the complete
unit and API integration suites; `Mobile` adds Mobile tests and a Windows app
build. Profiles work even in a clean checkout. They are additive: changed-file
checks, documentation suggestions, and manual review items remain in the plan.
A Backend profile can therefore also select Mobile checks when the diff needs them.
Commands and deduplication are shared with changed-file selection, not copied.

```powershell
# Preview first; add -Run to execute
./scripts/validate-change.ps1 -Profile Backend
./scripts/validate-change.ps1 -Profile Mobile -BaseRef origin/dev

# Inspect prerequisites without restoring, building, or repairing anything
./scripts/diagnose-environment.ps1
./scripts/diagnose-environment.ps1 -Profile Mobile
```

The diagnostic command defaults to Backend and accepts `-RepositoryRoot` pointing
to a checkout root containing global.json. It runs Git's version command and
`dotnet --version` from that root, allowing the CLI to enforce SDK selection and
roll-forward. Mobile also checks Windows and the installed MAUI Windows workload
with `dotnet workload list`. It reports restore-asset presence as information,
never as proof of freshness. These are inspection commands; no explicit network
probe, restore, build, install, cache deletion, or security change is performed.

Exit 1 means a prerequisite is blocked or inspection failed; exit 0 means only
the inspected prerequisites passed. Missing restore assets are informational:
normal validation restores them. NuGet connectivity, cached runtime packs,
generated import correctness, and build/test access remain unverified. Raw
command output is suppressed; if inspection is blocked, run the indicated version
or workload command directly and inspect its first actionable error. For the
observed Mobile import problem, follow [restore recovery](#historical-maui-restore-and-import-recovery).
For access failures, use supported approval mechanisms rather than changing policy.

See Microsoft's [SDK selection rules](https://learn.microsoft.com/en-us/dotnet/core/tools/global-json)
for how repository working directory affects SDK resolution.

## Selection and execution behavior

Preview prints changed paths, selected commands/reasons, detectable prerequisites,
and manual review items. It includes both sides of renames and deleted files,
deduplicates checks, and ignores Git-ignored untracked files. It reads Git and
checks tool availability; it does not restore/build/test or inspect workloads.

The executable mapping lives in [Validation.psm1](../scripts/Validation.psm1):

- Markdown/agent instructions select documentation checks only.
- Application, API, and Infrastructure select unit/API suites; Application
  interfaces also select Mobile. Web selects the unit suite.
- Sync services select the unit suite; local entities/abstractions also select
  Mobile. Mobile.Core and Mobile changes select portable Mobile tests, with a Windows
  app build for XAML, code-behind, resources, platform adapters, and MauiProgram.
- Contracts, Domain, project/dependency/SDK/build inputs select all three suites.
- DevHost and shared Core service registration select Mobile and API integration
  tests. These use the existing isolated API fixture and temporary SQLite.
- Changes to the helper select its own checks and documentation validation.
- Workflow/deployment changes select all suites plus documentation validation.
  Unknown paths select these and helper checks, with an explicit review warning.

Rules are additive except Markdown, which always selects documentation only.
Suite selection is deliberately conservative; it does not infer affected test
methods from filenames. Focused filters remain useful while iterating, but the
selected suites are the baseline for final validation. Review indirect callers,
API/DTO mappings, persisted fields, and shared behavior before reducing checks.
Code-only changes can also require an owning-guide update; the helper cannot
determine semantic documentation accuracy.

The helper also suggests owning guides for source, configuration, test, and
workflow paths. Each suggestion lists its triggering files and whether the guide
is already changed. Review affected claims against implementation and tests;
update the guide only when documented behavior changes. An already changed guide
still needs accuracy review. Suggestions are advisory, do not select additional
automated checks or affect exit status, and cannot cover every semantic dependency.
The mapping lives alongside check selection in Validation.psm1; the
[documentation map](README.md#guide-ownership) owns guide responsibilities.

Run mode executes each selected command once, sequentially, from the Git root
and reports status and elapsed time. Failed or blocked checks produce exit 1;
other selected checks still run. Mobile tests run on plain net10.0 without MAUI;
only the MAUI app build requires Windows and the MAUI Windows workload. It never installs tools/workloads, pushes, deploys, or runs
migrations. Missing/unsupported SDKs and other command errors remain failures.
Manual database/UI/deployment reviews are not executed or marked passed; exit 0
means only that selected automated checks passed (or preview succeeded).

The helper's tests cover profile selection, diagnostic failures with fake probes,
and representative instruction-only/mixed deployment paths. The filter fixture
checks the simple glob forms in the workflow; it does not run GitHub Actions.
They capture expected command and Git failures in disposable
fixtures, printing only their assertion summary when successful. An unexpected
entry-point assertion includes captured stdout/stderr for diagnosis. Real
validation failures still print their details and return a nonzero exit code.
CI runs these helper tests alongside documentation validation, using fake runners
rather than nesting real application test suites.

Both helper and documentation scripts support Windows PowerShell 5.1 and
PowerShell 7. If script execution or filesystem access is blocked, use the
client's supported approval mechanism or an authorized shell; do not change
execution policy or filesystem permissions just to avoid an approval.

## Broaden checks when behavior crosses boundaries

| Change | Relevant check |
| --- | --- |
| Markdown or agent instructions only | Documentation command below |
| Business services, validators, provider adapters, Sync, Web client/page logic | Catchlogr.Tests; use a focused filter while iterating |
| API routes, authentication, ownership | API integration tests plus affected unit tests |
| Mobile ViewModels, authentication, configuration | Mobile.Core tests on Linux, macOS, or Windows |
| XAML or platform behavior | Build the affected target; manually check the affected UI/device flow |
| Contracts or persisted fields | Affected server, sync, and mobile suites; verify all mappings |
| PostgreSQL schema | Review migration/snapshot and apply to a disposable local PostgreSQL database |
| SQLite schema | Exercise upgrade from an existing database; unit mocks do not establish compatibility |
| Workflow/Compose | Review triggers, jobs, paths, and service configuration; update CI-CD.md |

## Commands

After restoring the API, run `bash tests/postgres/trip-lifecycle.sh` from
the repository root with Docker, Python 3 and dotnet-ef. It generates EF SQL, loads
legacy trips, catches and photos into an isolated PostgreSQL 16 container,
applies the upgrade, and checks preserved relationships and constraints.
Separate PostgreSQL connections race catch inserts and time changes against
trip closure in both write orders. Each case checks that one conflicting
write fails and no fish lies outside the committed trip bounds.
On Linux the script mounts a temporary Unix socket inside the isolated
container to run the authenticated end-boundary and species correction tests against
PostgreSQL and real SQLite, including restart and a lost upload reply.
The same fixture checks planned-end creation, remote editing and removal.
The upgrade checks that ambiguous species text and fractional seconds survive
with null identity columns. The fixture rejects unknown private references and
dual identities and tests private create replay with two dependent catches
and a tally. The tally upgrade leaves old trips without memberships, enforces
one row per trip and identity, and preserves photos through removal. The
authenticated tests cover a lost PUT reply and recreation when a fresh
installation received the trip before its memberships. The next migration
preserves existing removed memberships with empty history. Authenticated tests
replay ten exact additions and one undo after a lost response, check a fresh
download including device ticks and remove only after undoing the rest.
The same lost-reply test repeats with one tap, six earlier fish in an
approximate interval and three with unknown timing. It checks all ten
correction targets and the original metadata after a fresh download.
The overlap tests pause two PUTs after both read the same state and discard
the first reply. Competing first creates, removal and recreation with or
without prior undo, and a quick addition followed by conversion each leave
one detail. Two conversions leave two distinct details. Foreground sync
retains the tally identity and clears all pending writes with no quick fish
left. PostgreSQL exercises the real repository and rollback. EF InMemory
lacks rollback, so the removal and quick addition cases inject the update
conflict before inserting the detail.
The fixture exercises authenticated cross-account requests and commits a competing
private create between lookup and insert for both same-owner and foreign
collisions. Portable Mobile tests inject a private list outage on a clean
account and verify that the visible trip shows both catches before the warning
clears, including after an interrupted retry or opening details during recovery.
They check page departure and account switching. A partial-download test
reopens SQLite with only the trip, prepares a tally offline and verifies
that the first foreground retry displays a downloaded fish and a second
membership on the same page. Dashboard tests exercise a
private first catch, rollback for a missing choice and replay after lost replies.

```powershell
./scripts/validate-docs.ps1

dotnet test tests/Catchlogr.Tests/Catchlogr.Tests.csproj
dotnet test tests/Catchlogr.Api.IntegrationTests/Catchlogr.Api.IntegrationTests.csproj

# Linux, macOS, or Windows; no MAUI workload
dotnet test tests/Catchlogr.Mobile.Tests/Catchlogr.Mobile.Tests.csproj
dotnet build src/Catchlogr.Mobile.Core/Catchlogr.Mobile.Core.csproj

# Example: focus on synchronization while iterating
dotnet test tests/Catchlogr.Tests/Catchlogr.Tests.csproj --filter "FullyQualifiedName~SyncServiceTests"
```

Once the affected suite passes, repeat it only after relevant changes or new
evidence. Use `--no-restore` only when dependencies are already restored; use
`--no-build` only when the matching configuration has been built since the last
code change. Report missing prerequisites instead of reporting a skipped check
as passing.

## Historical MAUI restore and import recovery

Before the Core extraction, Mobile tests referenced MAUI and could fail on Windows
with the Windows App SDK `CustomBeforeMicrosoftCommonTargets` import error.
A diagnostic restore had used a global `-p:TargetFrameworks=...` override across
a mixed single/multi-target project graph, leaving incompatible generated imports.
A normal restore with the original project properties repaired that observed case.
Current portable Mobile tests have no WinUI imports.

Avoid global TargetFrameworks overrides across mixed project graphs. Do not edit
NuGet-generated props/targets under obj. Missing runtime packs, denied package
access, and missing platform workloads are separate prerequisites. See
[NuGet build imports](https://learn.microsoft.com/en-us/nuget/consume-packages/package-references-in-project-files)
and [restore options](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-restore).

## Measured local baseline

Observed on Windows with SDK 10.0.401 (allowed by global.json roll-forward),
Release configuration, on 2026-10-09. Dependencies were already cached and
restore reported up-to-date; these are single observations, not cold-cache
benchmarks or CI timings. Test times below include the dotnet/test-host startup.

| Suite | Restore | Build without restore | Test without build | Result |
| --- | --- | --- | --- | --- |
| Unit | 1.97 s | 14.14 s | 4.82 s | 250 passed |
| API integration | 1.23 s | 5.65 s | 15.14 s | 23 passed outside sandbox |

A subsequent incremental restore/build took 1.34/3.02 s for Unit and
1.30/2.15 s for API. No source changed between the builds; shared assets were
restored again after the Mobile prerequisite investigation. The reduced build
times support retaining normal incremental builds instead of a custom cache.

The first API attempt inside the Windows sandbox failed 20 of 23 tests with
Windows Event Log access errors and took 100.48 s. The supported approved retry
passed without source changes. Do not treat sandbox failures as product
regressions or silently disable logging/security to make tests pass.

Mobile initially failed with NETSDK1112 (missing win-x64 runtime pack). An
approved diagnostic restore downloaded the dependencies but used a global
TargetFrameworks override, leaving incompatible generated imports for normal builds.
Follow-up on the same date repaired those imports with a normal restore and
successfully built the Windows Mobile app and test project in Release:
**58 tests passed, zero failed or skipped**, with test execution reported as 776 ms.
The build emitted five XC0025 warnings for bindings with explicit Source whose
compilation is not enabled; they did not prevent the build or tests from passing.
No application source, package versions, or build properties changed. This was
not a cold-cache run; runtime packs downloaded during the earlier attempt remained
available. See [import recovery](#historical-maui-restore-and-import-recovery).

The helper's own checks take approximately 7 s including disposable Git fixtures
and child-shell checks; documentation validation takes approximately 0.5 s here.
Use the timings printed by Run mode to track subsequent local observations.

Priorities supported by these observations:

1. Select only relevant suites; documentation changes need no MAUI/backend build.
2. Use normal incremental builds by default. Avoid repeating passing suites
   after unrelated edits; use explicit focused filters during iteration.
3. Diagnose sandbox/network/runtime prerequisites before blind retries. Reuse
   existing builds only with the configuration/target and freshness rules above.

The earlier CI review found separate unit/API jobs, a Windows Mobile job that installed MAUI,
and deployment tests that validate the deployed commit again. Their separation
provides isolation; the Core extraction keeps separate suites while moving Mobile tests to Linux. Historical runner/queue timings
were not available locally, so no CI speedup is claimed. Measure those before
changing job layout, caching, or required checks; deployment tests remain intact.

## Linux server verification

Observed on 2026-11-08 with user-local SDK 10.0.302, PowerShell 7.6.9, and EF CLI
10.0.14. The Backend profile restored and built successfully: **277 unit tests
and 40 API integration tests passed, with zero failures or skips**. Documentation
validation passed for 41 Markdown files; validation-helper checks passed with
89 assertions. These are observations, not pinned test counts or guarantees for
later commits. No live application/provider smoke check was performed.

Rootless Docker 29.1.3 and Compose 2.40.3 were verified separately with
`hello-world` and a disposable PostgreSQL 16 Compose service. Its health check,
SQL writes/reads, and host-to-container PostgreSQL protocol handshake passed.
The temporary container, network, and volume were removed. The Docker user
service was enabled and active with lingering enabled. This did not validate
application migrations or existing database upgrades.

The sandbox denied rootless socket access and initially blocked NuGet DNS and
PowerShell cache initialization. Supported approved execution outside the sandbox
succeeded without changing security settings. Future sessions must still check
their own permissions and prerequisites. See [local setup](../README.md#local-setup)
for shared secrets, worktrees, and rootless Docker. That backend-only verification did not cover Mobile tests or device behavior.
The subsequent Mobile.Core verification below covers portable mobile logic.

## Mobile.Core Linux verification

After building the Release Mobile tests on Linux, reproduce the CI boundary
check in a separate process. June 12 at local midnight in Stockholm falls on
June 11 UTC. Filtering June 12 must include Blank and exclude Dusk, which
started one local minute earlier.

```sh
export TZ=Europe/Stockholm
test "$(date -d '2025-06-12 00:00' +%z)" = +0200 &&
  dotnet test tests/Catchlogr.Mobile.Tests/Catchlogr.Mobile.Tests.csproj \
    --configuration Release --no-build \
    --filter FullyQualifiedName~HistoryTests.FilterSeasonAfterOfflineRestart
```

After the Core extraction, on Linux with SDK 10.0.302, all **75 Mobile tests
passed in Release**, with zero failures or skips. This includes the 65 existing
tests and ten new cases for configuration resources, trip saving/validation,
location permissions, offline refresh dispatch, and photo capture file handling.
The same 75 tests passed in Debug through the branch validation helper. The
standalone Core Release build completed with zero warnings or errors. The branch
also passed 277 unit tests, 40 API integration tests, documentation validation,
and 91 helper assertions. No MAUI workloads were installed. The helper reported
the Windows MAUI app build as blocked on Linux; camera/GPS/Shell/device UI checks
remain separate and were not established by these tests.

## What the tests establish

- Catchlogr.Tests uses xUnit, FluentAssertions, and NSubstitute. It includes
  application, provider, synchronization, and Web tests; it does not require MAUI.
- API integration tests host the API through CatchlogrApiFactory. By default it replaces
  PostgreSQL with EF Core InMemory, email with a capturing sender, and photos
  with temporary private storage. No real database or email credentials are
  needed. Only the disposable PostgreSQL rehearsal above tests the database constraints.
- Mobile tests target net10.0 and reference Mobile.Core, without a runtime identifier
  or MAUI workload. Passing them does not validate MAUI UI or device behavior.
- Documentation validation is offline and does not check external URLs or
  semantic accuracy. Review changed prose against its owning source files.
  It includes scoped AGENTS.md/CLAUDE.md under src/tests and Copilot instruction
  adapters; generated bin/obj/node_modules and directory reparse points under
  src/tests are skipped. It does not verify runtime instruction loading in an
  installed agent. See the [documentation map](README.md#agent-instruction-maintenance)
  for adapter maintenance and manual loading checks.

See [CI/CD](CI-CD.md) for where these checks run and
[README](../README.md) for local database setup and migration commands.

## DevHost validation

Build the console host without MAUI:

```sh
dotnet build src/Catchlogr.Mobile.DevHost/Catchlogr.Mobile.DevHost.csproj --configuration Release
dotnet run --project src/Catchlogr.Mobile.DevHost -- --help
```

`DevHostOptionsTests` and `DevHostSessionTests` run in the Mobile suite and cover
loopback endpoint restrictions, credential-argument rejection, temporary storage
permissions, token/file cleanup, and synthetic GPS. `DevHostScenarioTests` run in
the API integration suite and use real confirmed-account authentication, Core
HTTP clients, SQLite, and Sync. They cover successful upload/read-back, separate
accounts, rejected login, cancellation during upload, and an upload outage that
must not report success. They also discard successful create replies and reopen
SQLite before retry, with downloads both available and interrupted. Mobile's
`LocalDatabaseAccountIsolationTests` exercise the pre-key table upgrade.
The API fixture substitutes EF InMemory and captured email; these tests need no
MAUI, Docker, provider keys, or real credentials and do not establish PostgreSQL
behavior. See [DevHost usage](MOBILE_ARCHITECTURE.md#console-devhost) for a manual
local API run and its persistent server-side effects.

Observed on Linux with SDK 10.0.302 on 2026-11-08: DevHost built in Release with
zero warnings/errors; 277 unit tests, 95 Mobile tests, 44 API integration tests,
and 93 helper assertions passed. CLI help returned 0; a remote endpoint and
password argument returned 2 without printing the supplied synthetic secret.
Documentation validation passed. The Windows MAUI app build remained blocked on
Linux. No Docker/PostgreSQL application smoke run or device verification was
performed for this DevHost change.

## Isolated authentication and sync E2E

`tests/e2e/run.py` runs on a dedicated Linux Android host (recommended:
`agent-server`), separate from the deployed development VM and the general CI
runner. It creates a uniquely named Compose project using
`deploy/e2e/compose.yml`. PostgreSQL uses tmpfs, migrations run against only that
project's `catchlogr_e2e` database, and email goes to Mailpit. Photos use a
project-scoped disposable volume so bytes survive the tested API restart;
`down --volumes` removes that volume afterward.
The project uses its own bridge network. Weather/location origins point to
reserved `.invalid` names and account email goes only to Mailpit. No real provider
keys are supplied. This is not a network egress firewall; provider enrichment is
not covered by these scenarios.

Host prerequisites: Docker Engine with Compose v2 and daemon access, the .NET
SDK selected by global.json, Python 3.10+, Node.js 20+, OpenSSL, and (for the
Android flow) JDK 21, Android SDK, MAUI Android workload, an x86_64 emulator, and
the localhost Appium service described in [Android UI testing](ANDROID_UI_TESTING.md).
Load `~/.local/share/catchlogr-android/env.sh` on the existing agent-server.
Install the pinned browser dependency from each worktree.

```sh
npm ci --prefix tests/e2e
npm exec --prefix tests/e2e -- playwright install chromium
```

If Chromium reports missing OS libraries, use Playwright's documented
`playwright install-deps chromium` on the dedicated host; this may require
administrator access. Do not install a second Appium or Android SDK over an
existing working host setup.

The runner's cleanup safety checks need no Docker or emulator:

```sh
python3 -m unittest discover -s tests/e2e -p 'test_*.py'
```

Run the saved journey from the repository root of the commit under review.

```sh
python3 tests/e2e/run.py --scenario saved-trip
```

The runner builds the worktree's Local `com.catchlogr.e2e` APK and starts a
fresh stack before launching missing hosts for `emulator-5554` (AVD
`catchlogr-api36` by default). The automatic launcher uses a temporary AVD
overlay in low-RAM mode with 1536 MiB, two virtual cores, a 720×1600 display
at 280 dpi and Vulkan disabled. The APK build
disables persistent build servers to leave memory for the emulator, Appium
and browser on the shared host. Before installing or
clearing the E2E app, the runner checks that the selected emulator serial
belongs to the designated AVD. This check also applies to manually started
emulators and alternate serials. Set `E2E_AVD` to the exact name when using a
different dedicated AVD. The runner uses `adb` from `ANDROID_HOME` for these
checks and Android app preparation.
It registers and confirms `saved-journey@catchlogr.test` through the
normal API, Mailpit and Web flow. The fixture has one trip named **Willow Lake
morning**, dated June 12, 2025, and one **Northern pike** catch.
Appium signs in through the app and opens the trip. It verifies **Catches (1)**
and **Northern pike** on the trip screen, relaunches the app with its data
intact, and opens the trip again to verify both labels.

The result includes the commit, dirty worktree status, scenario, device,
journey steps, expected and observed outcome, and `pass`, `fail`, or `blocked`. Use a clean
worktree when reproducing a specific commit. The exit codes are 0 for pass, 1
for failure, 2 for a blocker, and 130 for cancellation. Host contention reports
the result in the console before allocating evidence.

For the full suite and the backend smoke check, run the following commands.

```sh
# API + PostgreSQL + captured email + actual Web page in headless Chromium
python3 tests/e2e/run.py --backend-only

# Android registration, login, data sync and recovery; export JAVA_HOME and ANDROID_HOME first
python3 tests/e2e/run.py --device emulator-5554
```

The backend-only check also seeds the saved trip and five-trip season under
separate confirmed identities. It checks the species references, zero outing,
and the original empty account through authenticated HTTP, then races
duplicate creates for one trip and two deliberately identical catches.
This runs without Android, Appium or a mobile build.

The full suite command expects a booted dedicated emulator and Appium at
`127.0.0.1:4723`. Use `python3 tests/e2e/ci.py` to run the full suite with
automatic host startup and CI artifact paths. Use a dedicated test emulator.

The runner waits for Appium before starting a missing emulator so Appium can
initialize before emulator boot competes for resources. It checks Appium again
before installation. The display and low-RAM settings apply only to an emulator
the runner starts. It verifies the AVD before changing density. On the
shared Linux host, keep `-lowram` with `-memory 1536` because the API 36 image
can otherwise raise the allocation to 2560 MiB. If Appium readiness times out
before APK installation, check the local run's `host.log` for emulator boot
completion and QEMU stalls, then check host memory and swap pressure. Keep
raw logs local. A startup timeout leaves the app journey untested.

Before installing, the runner checks `pm path android` on the selected AVD.
It uses `adb install --no-streaming` to transfer the APK separately from
package processing. If installation fails, compare the transfer and package
manager output with the local ADB transport log and teardown time. Emulator
shutdown can also cause a transport disconnect.

On Linux with `/proc/pressure/io`, a newly launched emulator gets 60 seconds
after density setup. The runner then checks full I/O pressure (`avg10`) every
five seconds and blocks installation if it stays at or above 10% through
180 seconds. Check the effective user quota on `/tmp` as well as free space.
On agent-server the read-only emulator wrote temporary QCOW2 overlays under
`/tmp/android-agent` even with `TMPDIR` set. One install consumed about
450 MiB. Check for abandoned overlays under the host lock before retrying,
and verify ownership, open handles and backing references before any cleanup.

The full flow registers a unique account through MAUI, observes the check-email
screen, verifies API and UI rejection before confirmation, finds that recipient's
email, opens its real Web confirmation URL in Chromium, signs in through MAUI,
and observes the empty trip list. It also verifies real access/refresh tokens,
authenticated collection access, and anonymous rejection through the API.
Backend-only mode performs registration/login through HTTP and omits Android;
it does not establish UI, synchronization, or camera behavior.

Ports are fixed and bound to loopback: API HTTP **15001** (Android Local
exception), **15002** for the upstream API behind the loopback proxy used
by the full Android journey and `favourite-switch`, API HTTPS **17160**, Web HTTPS **17056**, and Mailpit **18025**.
Local and CI invocations share the Linux host lock
`/tmp/catchlogr-android-e2e.lock` across worktrees. They hold it from before
host startup through teardown. A competing run exits immediately with a clear
blocker. The runner also reports occupied test ports. The E2E mobile
package's address is documented in [Mobile configuration](MOBILE_CONFIGURATION.md#dedicated-e2e-package).
PostgreSQL is not published. Generated TLS certificates last two days and are
removed after the run; Web trusts only the generated CA for its API calls.
Only the disposable Chromium context ignores certificate errors and restricts
requests to this test Web origin. Host trust and production TLS settings are
not changed.

On success, failure, Ctrl+C or SIGTERM, the runner removes its generated
Compose project, clears data for the E2E package it installed, and stops only
the emulator and Appium processes it started. It reuses existing ready hosts
and cached images and browser downloads. After SIGKILL or a host crash, use
`docker compose ls` to identify the exact `catchlogr-e2e-<run-id>` project
that needs cleanup.

Local evidence is stored under `${XDG_STATE_HOME:-$HOME/.local/state}/catchlogr/android-e2e/<run-id>/`.
It includes `result.json` and, on Android UI failure, a redacted hierarchy and
best-effort screenshot. Local runs prune evidence older than seven days and
oldest runs beyond 100 MiB total. CI keeps its existing upload paths under
`artifacts/e2e/<run-id>/` and [retention](CI-CD.md#android-e2e-ci).

Set `E2E_RECORD_VIDEO=1` to request video. Local Android capture is limited to
120 seconds starting after backend readiness, with the clip finalized during
teardown. A missing or empty requested Android clip reports a capture failure.
The auth suite also records the first account's Web confirmation
page when requested. Backend-only mode produces just that browser clip, and
the saved journey records just the emulator. Videos contain unredacted
synthetic test UI data. Keep raw Appium logs local because they can contain
entered credentials and confirmation URLs.

After authentication, the Android scenario creates a trip and catch through
MAUI and captures the emulator camera scene. The proxy holds the successful
catch create response while the tester changes the species to **Edited E2E pike**.
The journey releases the response, restarts and reconciles twice, checks the
edited fish and **Catches (1)**, and requests a capture in `edited/`. It verifies
the authenticated API records, parent GUID, fields, image bytes and anonymous
photo rejection. It then stops
only the generated Compose project's API, creates another trip and catch,
relaunches the app while the API is stopped to verify SQLite persistence, then restores
the API with the lost-reply proxy already armed.
The full journey drops the successful trip POST reply and interrupts the trip
download, restarts the app, drops the successful catch POST reply and restarts
again. It checks the perch and `Catches (1)` in trip details and requests a
capture in `recovered/`. These interruptions leave emulator networking enabled.

The scenario clears only the E2E package, signs in again, and verifies both trips
and their catches download into fresh local storage. During this check and when
opening the online trip to end it before the outage, a stale trip row click
triggers one fresh lookup and click. The harness never repeats the End Trip
click. Other failures propagate. It reports allowlisted WebDriver error categories
without response bodies. Run `node --test tests/e2e/android.test.mjs` to check
these rules with simulated responses. A SHA-256 comparison against
the private photo cache proves image bytes were downloaded. Another sync must
leave exactly two trips and two catches. The journey stops the API again, edits
the offline perch to **Recovered E2E perch**, restarts offline and leaves its
trip details open until the persistent sync problem appears. After restoring
the API it waits for authenticated readback
without navigation or refresh, checks unchanged trip and catch IDs, the absence
of a sync problem, **Catches (1)** and two server catches, and requests captures
in `pending/` and `automatic/`. This exercises service recovery with Android
networking enabled. Portable tests drive a simulated connectivity event and
portable stop/start entry points separately. Neither proves native callbacks.

For separate device acceptance, use an isolated emulator with the API running
and a seeded trip containing one of two server catches. Record original IDs
and network settings. Disable Internet access on the emulator, edit that catch,
restart offline, reopen details and capture the local edit. Confirm the API
still has the original species. Restore connectivity with details open. Without
refresh or navigation, verify authenticated readback of the edit, unchanged IDs,
two server catches, **Catches (1)** locally and no sync problem. Capture recovery.
Repeat with a distinct edit and background the app before reconnecting. Verify
the server still has the previous value while stopped. Resume the same process
and repeat the checks. Restore original network settings even on failure.

A second normally registered/confirmed
account must see empty collections and receive 404 for the first account's trip,
catch, and private photo. Using that second account, the journey races two
authenticated POSTs per key and checks one trip with two deliberately identical
fish under distinct keys. These checks exercise real PostgreSQL migrations, HTTP,
Identity, account-scoped SQLite, and the production sync orchestrator.

Finally the journey seeds **Reed Bay recovery** through the authenticated API
on the first account. Pull to refresh on Trips. The proxy holds the catch
response after the trip download. Restart the app, allow the startup refresh
to retry, then open the outing. Expect **Catches (2)** with **Bay perch** and
**Bay pike** once each. The journey requests a capture in `download-recovery/`.
This exercises interruption between streams. Portable SQLite tests inject
failures and cancellation inside each transaction.

The test uses stable AutomationIds and Android toolbar navigation. The camera
selectors target the existing API 36 emulator's `com.android.camera2` app; other
camera applications need corresponding selectors. It does not establish physical
camera behavior, photo replacement/deletion, arbitrary interrupted requests,
conflict resolution, deletion propagation, provider enrichment, or real Resend
delivery. The known reconciliation limits remain in [Sync strategy](SYNC_STRATEGY.md).

Observed on agent-server on 2026-11-13: the complete scenario passed through
`tests/e2e/ci.py`, including native camera capture, owner/anonymous photo access,
API-outage persistence/recovery, fresh app download with matching photo bytes,
repeat sync without duplicates, and second-account trip/catch/photo rejection.
Cleanup removed the generated containers, network, and photo volume; the ordinary
PostgreSQL container remained running. The Mobile suite passed all 97 tests,
including two new photo-client cache cases; four harness ownership/cleanup checks,
47-file documentation validation, 93 helper assertions, Compose configuration,
and workflow YAML validation also passed. Earlier backend validation passed 288
unit tests and 44 API integration tests. The Windows build remains unavailable
on Linux; the actual Android target builds with existing XAML warnings. No shared
database is used or reset. The host owner subsequently installed the Actions runner, which was verified
online and listening for jobs. The scenario result above is a local execution
of the CI entry point, not a completed GitHub Actions job.

## Agent Android verification

Write tickets with the starting state, user actions, and a visible expected
outcome. Include an app restart when persistence is part of the change. The
implementer runs the check or delegates it. The reviewer repeats it on the
exact review commit in a separate clean checkout and reports what they observe.
Routine checks run on the agent-server. Follow the [laptop verification runbook](ANDROID_LAPTOP_VERIFICATION.md)
for an owner-requested live or Samsung check.

Use the [isolated E2E prerequisites and environment](#isolated-authentication-and-sync-e2e)
from the checkout under test. Run `python3 tests/e2e/run.py --scenario saved-trip`
for the saved trip journey. Run `python3 tests/e2e/run.py --scenario trip-lifecycle`
for a fresh account, offline default start and end, zero after restart,
automatic upload, and interrupted review of two legacy rows with one fish.
The fixture inserts ambiguous rows into the disposable backend after migration.
It exercises Android reconciliation separately from physical database upgrades.

Run `python3 tests/e2e/run.py --scenario planned-end` to cache a future plan
in a fresh account, force-stop across its due time and relaunch with the API
stopped. Capture the prompt, choose **Keep fishing**, check **Active** and
the plan on the automatically resumed details screen, then
end explicitly, restart and verify both instants after reconnect. This tests
the return path. Separately check notification permission, background delivery,
rescheduling, removal, logout and account switching on Android.

Run `python3 tests/e2e/run.py --scenario fish-catalogue` with the dedicated
emulator initially connected. A confirmed account starts with an active trip
and one unidentified löja. With the API stopped and airplane mode enabled,
choose *Coregonus albula*, add gös by scientific synonym and makrill by English
name, and relaunch. Check the resumed trip, three catches and original text. Save a separate
private gös, restart offline and select that same private reference for another
catch. Expect five catches. After restoring connectivity, check accepted IDs,
one private choice shared by two catches and the unchanged legacy instant via
HTTP. Reopen search and verify both gös choices. The journey captures collisions,
offline counts and the reconnected picker.

Run `python3 tests/e2e/run.py --scenario empty-tallies` with the disposable
Android fixture. Start with an active trip, an unresolved fish and an
untallied pike. With the API stopped, photograph a catalogue gös, prepare its
tally through two names, remove and recreate it, then prepare a private gös.
Restart offline and expect totals of one and zero with three fish on the trip.
Reconnect and check both memberships, authenticated photo bytes and History.
Check the catalogue gös row for one and its private namesake for zero on the
live screen before restarting again. The journey saves captures after
removal, offline restart, reconnect and return to History.

Run `python3 tests/e2e/run.py --scenario tally-taps` on an isolated emulator
with its clock within two seconds of the host. Resume an empty active trip,
stop the API, prepare gös, tap **+** ten times and **−** once. Expect Quick,
Total and Catches to agree at each step. Undo the remaining nine.

During the last minute of the emulator's day or the first minute of the next,
the journey waits until 00:01:01 so the 00:00–00:01 interval precedes the tap.
Tap **+** once, use **Add several** for three fish in that interval
and two with unknown timing. Expect six. Undo once and restart offline with
five. Check the persisted interval and unknown group, undo the other unknown
fish, then the three earlier fish and the exact tap. Expect the row at zero.
Capture the partial group and zero states. Send ten
pluses and one immediate minus in one touch sequence without polling counts
between taps. Expect nine. With the app stopped offline, the journey reads the
disposable E2E package's SQLite history using `run-as` and a temporary copy.
Restart offline with nine, reconnect and compare all 40 operations in order,
including GUIDs, exact UTC strings and undo targets. Check the first ten times
against the tap windows, no detailed catches and nine in History. Capture ten,
burst, restart, reconnect and History. Portable tests inject delayed writes,
equal or reversed clocks, navigation, account changes and failed count reads.

Run `python3 tests/e2e/run.py --scenario counted-details` with an empty active
trip on the isolated emulator. The journey prepares gös offline, counts ten,
subtracts one, then opens **Detail a counted fish** for the newest remaining
tap. Expect eight quick and nine total. **Log detailed catch** adds a second
detail for ten total. Capture the conversion, restart offline and reconnect.
Check eight quick, ten total and two server details with the selected instant
preserved. Go offline again and add two fish in a rough interval, then detail
one. Repeat with two unknown fish. Restart and reconnect with ten quick and
four details. Check the two saved precisions and bounds against the additions.
Repeat in both themes and manually check cancellation, exact refinement,
editing species, photo retention and ending during a pending save.

Run `python3 tests/e2e/run.py --scenario history-filters` in an isolated
Android environment set to UTC or Europe/Stockholm. The fixture creates five
June 2025 outings with no coordinates. Start on Willow Lake morning with one
identified gös. Offline, filter Willow on June 11 to see only Blank with zero.
Selecting the catalogue alias Perca lucioperca leaves no matches. Extend
through June 14 to see only Willow Lake morning. The private namesake and
East Bay detail must stay out. Inspect the note, add two quick fish, check
three in History, force-stop and repeat offline. Reconnect, verify two taps
on the API, repeat the filters and reset to five. Capture the initial,
restarted, synced and reset lists.

Repeat in light and dark mode. For each theme also run
`python3 tests/e2e/run.py --explore --state season --minutes 30` to open
the same five-trip seed in a fresh interactive session. Prepare a second
confirmed empty account using the isolated registration and captured email
flow. Keep both accounts on the same device and backend.

1. In the first account, open Legacy and verify the unidentified text.
   Select private gös and verify only Private matches. Leave Willow and
   June 12 selected with the species filter, then sign out while online.
2. Sign into the empty account. Check the empty list, blank filter fields,
   and no selected fish. Search gös and confirm the first account's private
   choice is absent. The catalogue result remains available.
3. Stop the isolated API, force-stop and reopen the app. Repeat the empty
   account checks offline, then restart the API, sync and repeat them again.
   Verify authenticated trip, catch and private species lists are empty.
4. Sign back into the first account and verify the five outings and private
   selection still work. Record the commit, theme, observed counts and
   captures before switching, after restart and after sync. Repeat on the
   independent review checkout. Treat any leaked record or picker state as
   a failed check.

The portable
[season tests](../tests/Catchlogr.Mobile.Tests/Data/HistoryTests.cs) cover
local midnight, converted groups, corrections and account changes.

Run each dashboard journey separately on the isolated emulator.

```sh
python3 tests/e2e/run.py --scenario dashboard-light
python3 tests/e2e/run.py --scenario dashboard-dark
python3 tests/e2e/run.py --scenario dashboard-start-light
python3 tests/e2e/run.py --scenario dashboard-start-dark
```

Each starts with a fresh empty account. The first two cancel a detail before
logging the first catch. The last two explicitly start a named outing, verify
zero and add the first detail to it. All four save offline and check direct
resume after restart. Reconnection must produce exactly one trip and one
linked fish, retaining the chosen trip name for explicit starts. Each journey
checks History, review before another start and idle entry after ending.
It captures the offline, reconnected and idle screens and restores the
emulator night mode on normal cleanup.

Run `python3 tests/e2e/run.py --scenario favourite-switch` in UTC or
Europe/Stockholm on the English-language test emulator with its clock within
two seconds of the host. In the five-trip
season, pin private gös offline and count one alongside the existing
catalogue detail. Add the catalogue tally through its synonym. Expect two
fish, one per identity, after force-stop. Reuse the pinned private choice,
reconnect and compare both memberships with the API. Require one live
catalogue detail and one exact private addition within the tap window,
allowing for clock skew. Reject batches, undo or conversion operations.
Filter by Willow Lake and private gös and expect two of five trips. Sign out
through the overflow menu. The second confirmed account must have
no trips, private gös or pinned result before or after offline restart and
reconnect. At sign-in and after pulling to refresh on reconnect, the loopback
proxy observes successful trip, private species, tally and catch downloads
in order. The journey confirms their shared session through `/api/auth/me`,
checks the UI and reads all four collections with a separate login. It repeats
the authenticated reads after sign-out to catch late uploads, then signs back
in to check the second account’s empty log again. Return to the
first account and remove the favourite. Verify it stays removed after restart
with both totals intact and the same tap GUID and full UTC timestamp.
Run `node tests/e2e/favourite-checks.test.mjs` to exercise these assertions
with synthetic responses without a device.

**Independent functional repeat**

Use a separate clean checkout at the exact candidate SHA. Record the SHA,
device, clock zone, theme and starting data. Run the full auth/sync journey
for delayed edits, lost replies and interrupted downloads. Run the four
dashboard commands above. In each theme run the following on a dedicated
emulator with the chosen system theme already set. Check control reachability,
legibility and state changes in person, including after scrolling.

```sh
for journey in saved-trip trip-lifecycle planned-end fish-catalogue empty-tallies \
  tally-taps counted-details history-filters favourite-switch
do
  python3 tests/e2e/run.py --scenario "$journey" || break
done
```

Also upgrade an existing synthetic installation in place on an isolated
backend with two ambiguous outings, a linked photo and a pending edit.
Record original counts and relationships first. Verify explicit resolution,
offline relaunch, retry and authenticated readback without losing the edit or
photo. The saved runner clears its test package, so use a separate installation
for this check. Record actual counts, timing precision, any sync warning and
recovery, and redacted evidence at each transition. Report missing captures
and blocked steps. Stop acceptance for lost or duplicated data, cross-account
visibility or a blocked core action.

### Android presentation checks

Before device work run `python3 -B -m unittest discover -s tests/e2e` and
`node --test tests/e2e/android.test.mjs`. These cover declared text colour
pairs and capture redaction among other runner checks. They cannot establish
rendered contrast, focus order or touch geometry.

Use the independent functional repeat above on the same candidate and
synthetic fixtures in light and dark. Record Android version, usable width,
navigation mode, font and display size. Include a compact phone around 320–360 dp
wide. Repeat at default and maximum text size (200% on Android 14+), then
rotate with the keyboard open. Restore settings afterwards.

1. Start signed out. Enter invalid credentials and read the complete error.
   Check password visibility, Next and Go, registration and recovery. Scroll to
   the last field and submit action with the keyboard up. Back should dismiss
   the keyboard first. Cancel a first catch and confirm History stays empty.
2. Save a first catch, resume offline and verify direct active details. Open
   Add tally, search and press Back with the keyboard hidden. Expect unchanged
   counts and the same trip. Prepare two species including a long private name.
   Check visible Total and Quick and disabled minus at zero. Tap at unchanged
   screen coordinates across 9 to 10 with a long name and check that plus and
   minus stay put. Scroll to Add several and Log detailed catch. On an empty
   trip repeat 10 taps, undo, attach, then add a new detail. Expect 10, 9, 9,
   10. Cancel deletion and confirm 10 remains.
3. Use TalkBack by swipe and touch. Check heading order, editable fields,
   switch state, species names on plus and minus, favourite action, dates,
   timing choices and updated counts. Confirm Remove precedes Add several and
   Number of fish stays visible after typing. With values entered, listen for
   distinct names for start and end times and for catch and bait weights.
   Check that overlays exclude background controls. In History open Filters
   and Choose species. Back should close
   search, then Filters. Check the retained criteria, empty results and Reset.
   In Add tally, delay a private species write and try Back and Cancel. Expect
   the picker to remain open. Check selection after success and retained input
   with a retry message after failure. Confirm Cancel works again in both cases.
4. With sync interrupted, find the full problem and recovery action. Check
   disabled, pressed, selected and error states without relying on colour.
   Use Accessibility Scanner and manual inspection for 48 dp targets,
   4.5:1 text contrast and 3:1 control boundaries. Check the system bars,
   picker dialogs, large counts, notes and weather for clipping.
5. Pair matching light and dark captures for sign-in, idle and active trips,
   picker, batch, detail, trip editor, History and retry. Review private
   screenshots before sharing. Record missing evidence and separate human
   feedback on palette, density, thumb reach and clarity from test results.

Inspect runtime binding diagnostics while exercising the trip and catch row
actions, tally controls, location results and species results. The headless
build leaves explicit-source bindings for runtime evaluation (XC0025).

**Field outing script**

1. On a test account start with no active trip. End a blank trip and find
   its zero in History. Use Log catch to start another trip with one fish.
   Name the water, set a reminder and pin the species.
2. With the phone offline prepare two tallies. Count ten on the first,
   undo one, detail a remaining fish and log a new detail. Including the
   first fish, expect trip totals 11, 10, 10 and 11. Add two earlier fish
   and two unknown on the other tally for 15. Check both kinds of timing.
3. Put the phone away, reopen offline and keep fishing at the reminder.
   Confirm 15 and active status. End explicitly, reconnect and find the
   same outing by water, fish and local start day. Check again after restart.
4. Record what took too many taps, was hard to read outdoors or left
   uncertainty about saves. Keep actual field feedback separate from
   automated results and omit credentials, personal notes and exact spots.

To explore a ticket before a saved scenario exists,
launch an interactive session from that same entry point.

```sh
python3 tests/e2e/run.py --explore --state populated --minutes 10
```

`signed-out` opens the sign-in form and is the default. `empty` signs into a
confirmed synthetic account with no trips. `populated` signs into a fresh
account with the Willow Lake morning trip and one Northern pike catch, 42 cm
and 900 g. `season` signs into the five-outing History fixture described above.
The runner builds the checkout, starts its own isolated backend,
and holds the host lock while the session is active. The 1–30 minute UI window
starts when the runner prints `READY` and the path to `session.json`.

Keep the launcher in its own terminal. Read `session.json` for the loopback
Appium server, active session ID, emulator serial, package, expiry, and
observation path. Use that WebDriver session's `/source` and `/element`
endpoints to inspect the accessibility tree and act on XAML `AutomationId`
values or visible text. The existing [Android controls](../tests/e2e/android.mjs)
can join it with `new Android(sessionId)`. Leave session teardown to the
launcher. To restart in the same session, call `android.restart()` or use
Appium's `mobile: terminateApp` and `mobile: activateApp` with the reported E2E
package. The app data and disposable backend survive this restart.

For an interactive favourites check, use a fresh isolated account with an
active trip and a second confirmed account on the same Android device.
Start offline on **Add Catch**. Search *Perca lucioperca*, mark catalogue
gös as **Favourite** and select it. Search gös and save a private gös.
Mark the private result too. Capture the two distinct rows with the private
reference first and **Unfavourite** beside each. Select catalogue gös again,
restart offline and reopen **Add Catch**. Expect catalogue gös first and the
same private reference second, each once. Unfavourite catalogue gös and verify
the private row moves ahead. Unfavourite the private row and restart. Expect
both actions to read **Favourite** and catalogue gös to lead again. Search
*a* and use **Show more fish** to reach another page. Reconnect and switch
accounts. Capture the empty search without either shortcut and search gös
to confirm only the unpinned catalogue choice appears. Return to the first
account and verify the private reference and recent order survive.

When done, write the following JSON to a temporary file in the run directory
and rename it to the observation path in `session.json`.

```json
{
  "steps": ["Open the saved trip and its catch", "Restart and reopen the trip"],
  "expected": "The Northern pike catch remains visible after restart.",
  "actual": "The trip showed one Northern pike catch before and after restart.",
  "outcome": "pass"
}
```

Use `fail` when the behavior differs from the expectation and `blocked` when
you cannot exercise it. The launcher writes `result.json` with the observation,
commit and device, then exits. If teardown fails after submission, the final
result retains the steps and observed behavior, records the observation's
outcome in `observationOutcome`, and reports the runner failure in `runError`.
Ctrl+C cancels the run. Expiry without an observation reports `blocked`.
Completion, expiry and cancellation trigger teardown of the owned Appium
session, E2E app state and disposable backend.

Capture a screenshot in the run directory when a visible state helps explain a
result. `adb -s SERIAL exec-out screencap -p` can capture it on the dedicated
device. `E2E_RECORD_VIDEO=1` requests a launch clip. For a specific interaction,
leave `E2E_RECORD_VIDEO` unset and run this 15-second capture in a separate
terminal while the session is `READY`. Set `run_dir` from the `READY` path and
`serial` from the `device` field in `session.json`.

```sh
run_dir=/path/from/READY
serial=emulator-5554
(
    set -e
    adb="$ANDROID_HOME/platform-tools/adb"
    remote="/sdcard/catchlogr-e2e-$(basename "$run_dir")-interaction.mp4"
    trap '"$adb" -s "$serial" shell rm -f "$remote"' EXIT
    "$adb" -s "$serial" shell screenrecord --time-limit 15 --size 540x1200 --bit-rate 1500000 "$remote"
    "$adb" -s "$serial" pull "$remote" "$run_dir/interaction.mp4"
)
```

Exercise the interaction during the capture and wait for the pull to finish
before submitting the observation. The capture removes its run-specific file
from the emulator. Screenshots and recordings share the same
[local evidence retention](#isolated-authentication-and-sync-e2e).

## Android emulator and Appium verification

For emulator installation, Windows PowerShell setup, Appium screen interaction,
standalone APK builds, and the Linux agent-server baseline, see
[Android UI testing](ANDROID_UI_TESTING.md). These ad hoc checks are separate
from the automated Android E2E workflow above; the validation helper does not
launch a device.
