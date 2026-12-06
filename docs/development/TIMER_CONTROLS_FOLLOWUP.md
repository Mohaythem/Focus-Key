# Timer controls follow-up — 2026-10-16

## Latest correction — Fixed minute steps and automatic hours (2026-10-16)

- The user clarified that hours/minutes/seconds refer to timer display, not an adjustment-unit selector. Removed both unit pickers and their input/scale hooks. Today and Quick Overlay always send one-minute changes; held arrows and the single minus/plus beside Start remain.
- Today idle/active/navigation and the shared MiniTimer formatter display hours automatically at 60 minutes: 59:59, 1:00:00, 1:01:00 and 2:00:00. Quick Overlay cards already use automatic hours; its active countdown uses the corrected shared MiniTimer formatter.
- Settings persistence and session-state guards remain. This is a localized correction; no UI automation was performed.
- Targeted command: `dotnet test tests/FocusKey.Foundation.Tests/FocusKey.Foundation.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~TimerDurationEditingTests|FullyQualifiedName~QuickOverlayControllerTests|FullyQualifiedName~MiniTimer" --logger "console;verbosity=minimal"`: **68 passed / 0 failed / 0 skipped**. Includes 59/60/61/120-minute display boundaries. The prior 1,204-test full-suite result is historical, before this formatting correction.
- Release self-contained win-x64 publish succeeded under `artifacts/local-update/20261016-minute-only/`; NU1900 vulnerability-metadata warning remains. Local installation completed after normal shutdown and backup: 526 installed files matched payload SHA-256. Process 10292 started from the installed path; startup logs confirmed Today creation and Shift+F3 registration. Backup: `artifacts/local-update/20261016-minute-only/installed-before`. This update did not produce a new installer or change installed registration.


## Current behavior: repeat controls, time units and saved defaults

The latest user requests supersede the temporary five-minute behavior below.
The original Work/Break cards remain. Today uses a softer single focus outline and
one-pixel selection stroke. One minus button sits left of Start and one plus button
sits right of Start, on both Today and Quick Overlay. The buttons support holding.
Up/Down keyboard repeats are accepted; Left/Right still selects Work/Break.

A compact unit picker selects Seconds, Minutes or Hours. Each adjustment changes
one selected unit. The picker owns its native arrow/Enter/Space keys; the Start
shortcut does not intercept activation of either adjustment button. Modified arrow
shortcuts, historical dates and Running/Paused sessions cannot adjust durations.

Product timer edits now update persisted Work/Break defaults through the existing
SettingsService write gate. Relative changes use the latest stored value. Both
controllers queue accepted repeats and wait before Start. App broadcasts committed
values to Today, Quick Overlay and clean Settings duration fields. Settings edits
also update timer defaults. No active session record, schema or dependency changes
are required. The older temporary API remains for existing callers/tests, while
product composition uses the persisted callback. Read generations prevent an older
in-flight read from overwriting a just-saved duration. Save failures are reported;
refresh/reopen can recover the authoritative saved state.

All automated tests use isolated temporary databases. UI testing remains with the
user. Release build and full suite validation are recorded in PROGRESS.md. The new
final local package root is `artifacts/local-update/20261016-timer-polish-final/`. The final full suite passed 1,204/1,204; all 526 installed files matched payload SHA-256. Installed process 23928 created Today and registered Shift+F3. Shutdown closes input before draining accepted repeats; a focused regression test covers this boundary.


## Earlier correction: original design, keyboard adjustment (superseded below)

The user subsequently rejected the visible button arrangement described below.
Current behavior restores the original selection-card layout on both surfaces:
Left/Right selects Work/Break; Up adds five minutes; Down removes five minutes, only
before Start. There is no separate adjustment row and no active-session adjustment UI.
Held-key repeats and modified arrow shortcuts do not change duration. Today routes
the keys only from launcher focus, leaving sidebar, inputs, dates and scrolling alone.

Quick Overlay XAML is identical to HEAD. Today's selector block is restored from HEAD,
while its daily-history navigation remains. The existing temporary-duration controllers
are reused. Targeted tests passed 72/72 after keyboard wiring; the unchanged Foundation
code had passed 1,192/1,192 in the full suite before that final presentation change.
Actual keyboard interaction and visual acceptance remain with the user.

The obsolete visible-button review was cancelled after this scope change. A bounded
Antigravity review of exact current handler/controller excerpts was requested instead.
Current package root is `artifacts/local-update/20261016-keyboard/`; final provenance
and installed startup verification are recorded in PROGRESS.md. The package, hashes
and process evidence below describe the earlier visible-button installation.

The keyboard-layout installer was subsequently installed and opened successfully.
All 526 payload files matched installed SHA-256. Backup:
`artifacts/local-update/20261016-keyboard/installed-before`. Installed process 20328
created the main window and registered Shift+F3, according to the startup log.
This does not claim manual keyboard or visual acceptance.

Keyboard package provenance:

- Installer: 64,751,232 bytes, SHA-256 `13CB6AA5BCFBA139E836F87411D13232DDB8F45540D30321BBB189426EEECEBA`.
- `FocusKey.dll`: `4A449A3DA4EAAD45E7AC2D885EB26003314CE7DF3AB8E91CB4B63EE4F88E86B9`.
- `FocusKey.Foundation.dll`: `CF4AD64647593C3C8D9A91F1EEE2ED1CFF94C8A85855F8997030107DB5AEB4C9`.

The bounded Antigravity review of current keyboard/controller excerpts completed.
It confirmed the direction, busy/active, date/input/navigation and repeat guards.
Its additional observations were assessed against the full source: modifier handling
for old Left/Right/Enter/Space and active Left/Right event handling predate this change;
the new Up/Down path already has modifier and state guards. The paused-focus concern
assumed a separate Continue control, but this overlay intentionally reuses PauseButton
as Continue while paused. No final keyboard correction was needed. Broader pre-existing
shortcut behavior was not expanded into this visual-preservation request.

## User-selected behavior

The user requested three corrections after trying the Phase 24 build:

- Remove duration adjustment after a session has started, including Paused sessions.
- Put minus/plus inside each Work and Break selection card; remove the separate
  adjustment row below the cards. Apply this to Quick Overlay and Today.
- Update the locally installed application. This does not authorize a public release,
  version bump, commit or push.

## Implementation

`QuickOverlayWindow.xaml` now places the duration and its two buttons inside the
bounds of each selection card. Selection and adjustment buttons are siblings in a
shared Grid, avoiding nested Button controls. The active-session buttons and the
separate prepared-duration row are removed.

`IQuickOverlayDurationView` events carry session type and direction. The overlay
controller updates that card's temporary duration and selects it. It rejects adjustment
while Running or Paused, even if an event arrives outside the UI. The active-adjustment
callback is removed from the overlay controller and App composition.

Today uses the same card arrangement. `TodayController` owns temporary prepared
durations, exposes them for rendering, and passes the chosen value through the existing
explicit-duration Start path. It rejects changes while active, busy, hidden or historical.
Temporary values survive refresh, but reset on fresh entry, date navigation or return
from an active session. Defaults in Settings are unchanged.

Both windows let native Enter/Space handling activate a focused adjustment button;
their general Start/Pause key handling does not intercept that action. Existing initial
focus, Esc dismissal, session colors, Reports behavior and daily history remain.
Actual keyboard and visual acceptance belongs to the user; no UI testing was automated.

The engine's existing adjustment API is retained and covered by its earlier tests,
but no product UI invokes it. This follow-up removes the user-facing feature without
rewriting persistence, checkpoint or recovery behavior.

## Verification

- Targeted overlay/prepared-duration tests: 72 passed, zero failed, zero skipped.
- Full Foundation suite: 1,192 passed, zero failed, zero skipped (47 seconds).
- Command: `dotnet test tests/FocusKey.Foundation.Tests/FocusKey.Foundation.Tests.csproj -c Release --no-restore --logger "trx;LogFileName=timer-controls-followup.trx"`.
- Self-contained win-x64 Release publish succeeded. A separate BaseOutputPath kept
  the currently running test build untouched during compilation.
- Command: `dotnet publish src/FocusKey.App/FocusKey.App.csproj -c Release -r win-x64 --self-contained true -o "D:\Focus Key\artifacts\local-update\20261016-controls\payload" -p:BaseOutputPath="D:\Focus Key\artifacts\local-update\20261016-controls\build\" --no-restore`.
- NU1900 reported unavailable NuGet vulnerability metadata. Compilation and tests passed.
- Payload scan found no databases, logs, source files, debug symbols, tests, historical
  repair utility or process harness.
- Inno Setup 6.7.3 compiled the local update successfully in 98.187 seconds.
- `git diff --check` passed.

New regression coverage checks card-specific intent, Running/Paused rejection, Today
temporary overrides and Start, default preservation, fresh-entry resets, historical
date guards and minimum-duration rejection.

Antigravity job `agy-78592012` performs read-only review of the card arrangement and
controller paths. Its final findings and any corrections are recorded in PROGRESS.md.

## Local package and installation boundary

Package root: `artifacts/local-update/20261016-controls/`.
The generated installer script uses the existing product identity and version 1.0.1,
but reads this task's isolated payload and writes a separate local installer.
The tracked installer script, published release/tag and prior release artifacts remain
unchanged. The generated script uses normal application-close behavior instead of force.

Installer: `installer/FocusKeySetup.exe`, 64,749,906 bytes.
SHA-256: `F7E71D9AC7F9BAB6D09D761390FCA34AF2B14DCA03F1D6D3F547714B3DA7D36C`.

Payload SHA-256:

- `FocusKey.dll`: `B3915A7141119A73FB28C0DB343D819782E8B1CE6395E417CB7A2C429DD06C98`.
- `FocusKey.Foundation.dll`: `CF4AD64647593C3C8D9A91F1EEE2ED1CFF94C8A85855F8997030107DB5AEB4C9`.

`InstallLocalUpdate.ps1` requests normal shutdown of the known Focus Key processes,
backs up the installed program directory to `installed-before`, runs the local installer,
checks SHA-256 for every payload file at the installed destination, and launches the
installed executable. No real database or historical repair tool is targeted. Installation
and startup results are recorded in PROGRESS.md after execution.

Installation completed successfully on 2026-10-16. All 526 installed payload files
matched SHA-256. The old test process exited normally; backup is in `installed-before`.
The installer log reports success and no Windows restart. Process 26900 started from
the installed path. The application log confirms schema 14, existing settings loaded,
main-window creation and Shift+F3 registration. This is installation/startup evidence,
not keyboard, layout or visual acceptance.
