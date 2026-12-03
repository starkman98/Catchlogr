# Laptop-local Android verification

Run routine Android verification on the agent-server. Use this runbook when the
owner requests a live demo on a laptop emulator or a check on a specific Samsung.
The QA bot, Android tools, device connection, and isolated test stack run on the
laptop. Start the first handoff with an existing suitable E2E APK and a small
visible check.

## Confirm the route and permissions

1. The owner confirms the laptop, the OS account running local Orca, and the
   exact QA bot. In the bot's laptop terminal, `whoami` identifies that
   account. Check that it can access the dedicated Catchlogr
   checkout or approved APK, Android SDK and target device, and disposable
   backend tooling when needed. The bot uses approval-based permissions. The
   owner reviews the paired-client access policy and retains approval over
   requests and device actions. If the route is configured to run unattended,
   the approval behavior is unknown, or required access is missing, report
   **blocked**.
2. Resolve the Orca executable using the installed `orca-cli` skill and run the
   commands below with that executable. On Windows, use `orca.exe` for mail
   instead of `orca.cmd`. Load the version-matched guides on the relevant host.

   ```text
   orca skills get orca-cli
   orca skills get orchestration
   orca skills get orca-emulator-android
   orca bot list --json
   orca orchestration send --help
   ```

3. On the server, match the owner-confirmed laptop in `result.clients` from
   `bot list`. Copy its `onClient` selector and the bot's `id` from that
   client's `bots` list. A paired client can appear here even if
   `orca host list --json` shows only the server. If the client or recipient
   is absent, disconnected, or ambiguous, report **blocked** and let the owner
   resolve it.

## Send one approved request

Put the following in a local brief file.

- Ticket, requested device (laptop AVD or explicitly selected Samsung), and
  run time limit.
- Repository and full commit SHA available to the laptop, or the approved APK
  location, SHA-256, package ID, version, and supported ABI. Include the APK's
  source commit when known. For an APK with backend checks, identify the
  compatible isolated backend revision. A server-local path or branch name
  alone is insufficient build identity.
- Starting state (signed out, empty synthetic account, or specified synthetic
  trip and catch), user actions, and visible expected outcomes. Include a
  restart step when persistence matters and specify any requested capture.

For the first run, start signed out, open Catchlogr E2E, tap **Create a new
account**, and verify the registration form appears. Return to the sign-in
screen without entering any credentials.

From the server, send after the owner has requested the specific run. Replace
the examples with the values from `bot list` and the path to the brief.

```text
orca orchestration send --on-client "CLIENT_SELECTOR" --to "bot:BOT_ID" --type handoff --subject "Catchlogr Android verification" --body-file "handoff.md" --json
```

Record the message ID for correlation. If Orca asks for the laptop owner's OK,
wait for that decision. A delivery receipt establishes delivery state. Wait for
the bot's result before reporting a pass. If Orca refuses delivery or returns an
uncertain outcome, follow its instructions and avoid sending a duplicate.

## Prepare the laptop run

1. For a source build, check `git rev-parse HEAD` against the requested full
   SHA and confirm `git status --porcelain` is empty in the dedicated
   checkout. For an x86_64 laptop AVD, run the following PowerShell build
   from the repo root after setting up the SDK and JDK. It uses the same
   flags as the [Android runner](../tests/e2e/android_host.py). Use the
   resulting `src/Catchlogr.Mobile/bin/Local/net10.0-android/android-x64/com.catchlogr.e2e-Signed.apk`
   only after the build succeeds. [Windows Android prerequisites](ANDROID_UI_TESTING.md#windows-prerequisites)

   ```powershell
   $androidTargets = (Resolve-Path tests/e2e/android-only.targets).Path
   dotnet build src/Catchlogr.Mobile/Catchlogr.Mobile.csproj -f net10.0-android -c Local -p:RuntimeIdentifier=android-x64 "-p:DirectoryBuildTargetsPath=$androidTargets" -p:AndroidPackageFormats=apk -p:EmbedAssembliesIntoApk=true "-p:AndroidSdkDirectory=$env:ANDROID_HOME" "-p:JavaSdkDirectory=$env:JAVA_HOME"
   if ($LASTEXITCODE -ne 0) { throw 'E2E APK build failed' }
   ```
2. For a supplied APK, compare the SHA-256 (for example
   `Get-FileHash -Algorithm SHA256 <apk>` in PowerShell) with the brief.
   Use Android SDK Build Tools' `aapt2 dump badging <apk>` to verify the
   package, version, and native ABI. Verify the package and target ABI for
   source builds too, and record the produced APK's hash. Use only a trusted
   test APK with a confirmed isolated endpoint. Leave the normal Catchlogr app
   installed with its data intact.
3. Discover devices with `orca emulator devices --json` and `adb devices -l`
   on the laptop. For live demos use a dedicated local AVD. After boot, record
   its adb serial and confirm the model, Android version, and ABI. For a
   Samsung run the owner explicitly approves the particular device and
   authorizes its adb connection and the intended install or reset. Match its
   serial and model with the owner, check `adb -s SERIAL get-state` reports
   `device`, and query `ro.product.model`, `ro.build.version.release`, and
   `ro.product.cpu.abilist` using `adb -s SERIAL shell getprop`. Keep that
   serial explicit in every device command. Stop if the target or ownership
   of existing E2E app data is uncertain.
4. The current E2E runner builds for x86_64 emulators and rejects physical
   serials. Its Local E2E APK points at the emulator-only address
   `http://10.0.2.2:15001`. For a Samsung check, require an approved test
   APK compatible with that device's ABI and, for networked steps, a
   reachable isolated API with trusted HTTPS. Otherwise report **blocked**
   for the affected steps. Keep Android security settings, the regular app,
   personal accounts, files, photos, and device-wide permissions out of the run.
   [Dedicated E2E package](MOBILE_CONFIGURATION.md#dedicated-e2e-package)

## Isolate data and exercise the UI

Use the [isolated E2E stack](VALIDATION.md#isolated-authentication-and-sync-e2e)
for backend-dependent checks. On a supported laptop host, use the verification
runner's launch flow when the selected revision supports the requested starting
state and session type. The saved E2E runner builds its own APK and exits after
the journey. Use a manual session for an exact supplied APK.

For a manual emulator check that needs the backend, use the matching checkout
and a uniquely named `catchlogr-e2e-<run-id>` Compose project. Check that all
four loopback ports in the validation guide are free. In a private temporary
directory, generate short-lived TLS files using the [E2E host helpers](../tests/e2e/host.py).
Set `E2E_CERT_DIRECTORY` to that directory and `E2E_DB_PASSWORD` to a new
disposable password in the local shell environment. From the matching checkout,
run the following, using `python3` if that is how Python 3 is installed. Stop if
the preflight or certificate generation fails. Use the same project name and
environment for teardown.

```text
python -c "import os, sys; from pathlib import Path; sys.path.insert(0, 'tests/e2e'); from host import certificates, require_free_ports; require_free_ports(); certificates(Path(os.environ['E2E_CERT_DIRECTORY']))"
docker compose --project-name catchlogr-e2e-RUN_ID --file deploy/e2e/compose.yml up --build --detach
```

Confirm the API responds at `http://127.0.0.1:15001/health`, Mailpit responds
at `http://127.0.0.1:18025`, and the account confirmation page is reachable
at `https://localhost:17056/confirm-email` with the generated CA trusted only
by the disposable test client. Use a fresh project for each run. Register
synthetic accounts and confirm them via Mailpit. For a populated starting
state, use the runner fixture if available or create the brief's known trip
and catch through the app before the check. Keep personal photos and locations
out of fixtures. A signed-out, UI-only smoke check can leave the backend off
if the expected screens require no service calls.

After confirming the test package and approved serial, install and launch
locally. Replace `SERIAL` and the APK path with the verified values. Use the
run-owned package state only. For an existing E2E package, use `--reinstall`
only after confirming it belongs to this test setup and that replacing it is
approved. The clear command below is for a fresh run, before any fixture setup,
or for cleanup after the run.

```text
orca emulator attach SERIAL --json
orca emulator install "catchlogr-e2e.apk" --device SERIAL --json
adb -s SERIAL shell pm clear com.catchlogr.e2e
orca emulator launch com.catchlogr.e2e --device SERIAL --json
orca emulator ax --device SERIAL --json
```

Follow the brief through the visible UI in laptop Orca or via Appium with the
same explicit device. For a restart, force-stop only `com.catchlogr.e2e` and
launch it again with the same app data and backend. Keep capture off by default.
Take screenshots for meaningful states and a short recording only when the
owner requests it or approves it to show motion. Review captures for secrets,
notifications, and personal data before sharing. Keep temporary media in the
run's ignored artifacts, within the verification runner's retention limits
where applicable, and remove manual captures after review.

On completion, failure, cancellation, or timeout, end the UI session, release
the Orca helper with `orca emulator kill --device SERIAL --json`, and close
only tools started for this run. Let the runner clean up its own resources. For
a manual run, clear or remove only its test package data on the approved device
and stop only its Compose project, including volumes.

```text
docker compose --project-name catchlogr-e2e-RUN_ID --file deploy/e2e/compose.yml down --volumes --remove-orphans
```

After teardown, remove the run's TLS files and unset the disposable environment
variables. If cleanup is incomplete, report what remains and which run owns it.

## Return and record the result

The laptop bot replies to the incoming Orca message. The server checks its own
mailbox for the reply. Keep any approved capture accessible through an
owner-approved location and include its reference in the reply.

```text
orca orchestration reply --id MSG_ID --body-file "result.md" --json
orca orchestration check --json
```

The result includes the request ID, commit and/or APK SHA-256 and version,
package ID, device type/model and Android version, starting state and isolated
backend used, each step's expected and observed outcome, **pass / fail /
blocked**, cleanup status, and any approved evidence. Use **fail** for an
observed mismatch and **blocked** for steps that could not be exercised.

Live acceptance requires the owner and paired laptop to confirm the OS account,
permissions and recipient, approve one actual handoff, observe a local install
and visible check, and verify that the result returns through Orca. A Samsung
run additionally requires the owner's explicit device selection and approval.
Record a blocked route or check as such until it can be exercised.
