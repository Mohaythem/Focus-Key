# Phase 24 — Session Reliability, Quick Timer Controls and Daily History

Current timer UI policy is superseded by the user's [2026-10-16 follow-up](TIMER_CONTROLS_FOLLOWUP.md):
pre-start adjustment only, inside both Work/Break cards in Quick Overlay and Today.
The lifecycle audit and recovery policy below remain applicable.

Date: 2026-10-15. Baseline: `96b506649b2d9195fdd8e0c7d95712f12fec5bb6`.
Branch: `native/phased-rewrite`. Version remains 1.0.1.

## Acceptance boundary

The backend is implemented and tested. During this task the user reserved all further
UI testing for themselves. No UI acceptance is claimed. No commit, push, tag,
installer, version change or release is authorized.

## Root cause

Start already committed its INSERT before returning successfully. SQLite uses an
immediate transaction and a unique active-session index. The problem was not an
in-memory-only session or a deferred INSERT. No real user database was inspected.

The baseline engine did not checkpoint progress. Startup recovery interrupted an
early leftover Running row at `StartedAt`, losing its unpersisted running leg. An
initial session therefore credited zero time. Restart at or after the deadline instead
marked the row Completed and credited its full plan, including application absence.

Today correctly removed terminal rows from the active hero. Its activity list used
wall-clock `ActualDuration`, which also included pauses. Sessions belong to their
local start day, and previous-day navigation was absent. These paths could make
partial time or earlier sessions appear absent. This source audit does not establish
the actual contents of the user's database.

## Persistence guarantees and uncertainty

- Successful Start still commits the row immediately.
- The existing completion scheduler now checkpoints Running sessions at a nominal
  30-second interval. Idle and paused sessions have no checkpoint timer.
- A checkpoint moves whole observed seconds into `accumulated_active_seconds` and
  advances `resumed_at_utc` by the same interval. Planned end remains unchanged.
  Subsecond remainder stays in the current running leg.
- Existing pause/continue fields, repository transactions and expected-row comparison
  are reused. No schema migration, package or runtime dependency was added.
- Failed writes leave saved progress intact; the scheduler reports and retries after
  ten seconds. A stale writer cannot overwrite a newer transition.
- Startup always interrupts leftover Running at its saved `ResumedAt`, before or after
  the deadline. Credited time is the saved accumulated duration. Application absence
  is never credited. Recovery is idempotent and does not replay notifications.
- A legacy row without checkpoints cannot recover its last unsaved running leg.
- Paused rows retain the existing policy: they survive shutdown/restart as Paused.
- A Pause request that wins exactly at the deadline now sends completion once through
  the existing notification gate. Terminal rows otherwise remain unchanged.

Uncertainty is the interval since the last successful checkpoint: normally less than
approximately 30 seconds plus scheduling delay and subsecond rounding. This is not a
hard real-time guarantee. Failed writes, suspension and OS scheduling can increase it.
Existing WAL/NORMAL settings protect committed records against process termination;
they do not guarantee all recent commits survive hardware power loss. The force-kill
fix does not depend on shutdown handlers.

## Interrupted-session audit

| Scenario | Policy | Verification |
| --- | --- | --- |
| Normal completion | Completed at planned end; credited plan; one notification | Backend tests |
| Explicit Stop | Stopped with actual active time before deadline; Completed if already due | Backend tests |
| Main-window Hide/minimize | Process and timer continue | Source audit; UI reserved for user |
| Close-dialog Quit / tray Exit | Interrupted at known exit, or Completed if due; Paused survives | Source routing and backend tests |
| Crash | Last saved progress becomes Interrupted on restart | Backend and real process-kill tests |
| Task Manager End Task | Same checkpoint fallback as hard kill | Backend process tests; literal Task Manager interaction unexecuted |
| Hard kill | Row survives; restart interrupts at saved progress | Real child-process start/kill/restart |
| Windows shutdown/restart | Checkpoint fallback if normal cleanup is unavailable | Source audit; physical restart unexecuted |
| Sleep/resume before deadline | Existing UTC wall-clock countdown includes sleep (unchanged) | Backend timer/resume tests; physical sleep unexecuted |
| Sleep/resume after deadline | **REPEALED** (was: live process completes at planned end, including sleep). A resume with a still-Running overdue session records it Interrupted at the last durable checkpoint — sleep is never credited | `ResumeInterruptTests` |
| Restart before planned end | Interrupted at saved progress; no automatic resume | Deterministic and real process tests |
| Restart after planned end | Interrupted at saved progress; no fabricated completion | Deterministic and real process tests |
| Clock changes | Existing UTC wall-clock policy: forward can complete; backward extends countdown; saved progress does not regress | Clock and checkpoint tests |
| Cross midnight | **REPEALED** (was: whole session belongs to local start day). Credited time is now split across local days by wall-clock overlap, conserving `EffectiveDuration`; session counts stay with the start day; the current hero can still show a prior-day active session | `SessionDayAttributionTests` + daily/reports/streak split tests |

Sleep retains the existing product policy. A live sleeping process and an exited process
are different cases. Antigravity suggested changing sleep accounting and adding
synchronous shutdown handlers. These were not adopted: they change timer semantics
and cannot guarantee cleanup on force kill. No activity-monitoring claim is made.

## Timer controls

Quick Overlay has minus/plus controls near the prepared duration and active countdown.
Each accepted step is exactly 300 seconds for Work or Break. Preparation belongs to
that overlay opening. It survives refresh but resets on reopen or return to idle after
a session. It never writes Settings.

Settings permit positive whole seconds. Quick adjustments use one second through
24 hours, preserving configured seconds. A step beyond a boundary is rejected rather
than clamped to a smaller increment. An unchanged configured default still uses the
existing Start route, including defaults outside the quick-control range.

Active adjustment preserves identity, start, elapsed and status. Its target must exceed
elapsed time, and an overdue Running session cannot be revived. Planned duration and
observed progress commit atomically, so repeated adjustments cannot postpone progress
persistence indefinitely. The coordinator serializes adjustment with other lifecycle
commands and re-arms scheduling. Paused adjustment does not continue the session.

Commands are disabled while an accepted asynchronous change is in progress. The engine
serializes concurrent accepted calls without losing updates. Failure feedback preserves
the saved row. Esc dismissal and the no-X design remain. Enter/Space on adjustment
buttons use native activation instead of the global Start/Pause shortcut. Actual
keyboard, focus, themes and layout remain unverified by this agent.

## Today and daily accounting

Today already existed and was accessible. This extends its existing page, service and
controller. Previous/next navigation clamps at today; a Today action returns to the live
local date. Fresh entry resets to current. Refresh while browsing history preserves the
selected date. Refresh generations reject stale out-of-order reads.

Queries use SQLite, local start-date membership and the existing timezone-safe query
envelope. Future-started rows are excluded. Only today's projection exposes the current
session. Empty days have an empty state. The display scheduler refreshes the visible
daily page at midnight, including idle/paused cases; hidden pages do not poll. UI
execution of this behavior is reserved for the user.

Existing metric definitions remain: Work/Break time includes effective duration from
Completed, Stopped and Interrupted rows. Completed Work count includes only Completed
Work; completion rate retains its existing denominator. These time totals must not be
described as completed-only focus. Activity now displays `EffectiveDuration` for terminal
rows, excluding pause gaps. Interrupted rows remain explicitly visible. Reports
controller/current-Week behavior is unchanged.

## Antigravity delegation

Gemini Antigravity used `Gemini 3.8 Flash (High)` for read-only investigation:

- `agy-c3a1d8dd`: engine, storage, recovery, lifecycle and tests; completed.
- `agy-bfb884ca`: overlay, Today, Reports reuse and keyboard routes; completed.

Codex checked findings against source, HEAD and executed tests. The reports mixed some
new code with baseline observations; those statements were not accepted as baseline
evidence. Their unsupported build/test claims were also not adopted. The root cause
was independently confirmed. Five/ten-second checkpoint suggestions were not adopted;
30 seconds limits background writes and its uncertainty is documented.

Final review `agy-025512db` failed with `No execution backend available`. A model-list
retry reported `Antigravity language server is not running or unreachable`. After the
user confirmed the IDE was running, connection recovered and final review
`agy-f0054afe` completed. It identified repeated-adjustment checkpoint postponement
and a minimum-date query underflow. The first had already been fixed during the review;
its regression passed. The second was fixed by clamping the UTC query envelope and
testing UTC/-14/+14 offsets and minimum-date navigation. The review's statement that
a test failed described an earlier source snapshot, not an executed test result.
Final verification covers both fixes.

## Changed-file responsibilities

| Files | Purpose |
| --- | --- |
| Foundation `Sessions/SessionEngine.cs`, `SessionCoordinator.cs`, `SessionRecovery.cs`, `SessionRecord.cs` | Checkpoints, startup policy, explicit-duration Start, adjustment and field documentation |
| `Sessions/SessionDurationAdjustment.cs` | Five-minute step and quick-control bounds |
| `Sessions/CompletionCoordinator.cs` | Checkpoint scheduling, lifecycle serialization, notification coordination |
| `Overlay/IQuickOverlayView.cs`, `QuickOverlayController.cs` | Duration contract, temporary state and command flow |
| `Today/TodayController.cs`, `TodayService.cs` | Daily selection and SQLite projection |
| App `App.xaml.cs`, `MainWindow.xaml`/`.cs`, `Overlay/QuickOverlayWindow.xaml`/`.cs` | Integrate existing UI; user owns UI acceptance |
| New checkpoint/adjustment/daily/process tests and existing overlay tests | Regression coverage |
| Existing recovery/race/scheduler/daily tests | Replace superseded recovery/scheduling expectations; retain safety checks |
| `tests/FocusKey.ProcessHarness/`, test project and `FocusKey.slnx` | Test-only child-process host; never shipped with the app |
| This report, `PHASES.md`, `PROGRESS.md` | Audit, policy and verification |

## Verification and remaining limits

```powershell
dotnet test tests/FocusKey.Foundation.Tests/FocusKey.Foundation.Tests.csproj -c Release
dotnet build src/FocusKey.App/FocusKey.App.csproj -c Release
```

Final executed verification: 1,186 passed, zero failed, zero skipped (53 seconds).
App Release build succeeded with one NU1900 warning and zero errors (24.03 seconds).
Final commands used `--no-restore`; tests also used
`--logger "trx;LogFileName=session-reliability.trx"`. Commands without `--no-restore`
also ran before the final boundary correction. Full command/results context is in PROGRESS.md.
TRX: `tests/FocusKey.Foundation.Tests/TestResults/session-reliability.trx`.

The process test starts four isolated children for Work/Break and before/after-deadline
recovery. It checks immediate persistence, waits for a real checkpoint, kills the child,
starts a new recovery process, and checks identity, status, duration, repeated recovery,
row count, daily projection and `PRAGMA integrity_check`. No WinUI process is involved.

Test and App builds reported NU1900 because NuGet vulnerability metadata was unavailable at
`https://api.nuget.org/v3/index.json`. This is separate from test outcomes. An early QA
launch overlapped a build and caused a file-copy lock; only the isolated QA process
was stopped, and subsequent builds passed. Those attempts establish no UI acceptance.
Temporary smoke-probe edits were removed.

The installed process, real database, `old data/`, published release and version were
left unchanged. UI smoke tests, literal Task Manager interaction, physical sleep/restart,
keyboard and visual acceptance remain for the user. No completion claim includes them.

## Policy change: sleep accounting (2026-11-28)

The sleep policy recorded above — *"live process completes at planned end, including sleep"* — is
**repealed**. When the machine resumes and a session is still Running past its planned end, the
session is recorded **Interrupted** at its last durable checkpoint (`ResumedAt`), and the sleep is
never credited.

- Inference rule: an awake machine completes a session within one checkpoint interval (30 seconds)
  of the planned end. Still-Running-and-overdue at resume therefore proves the machine slept
  (or hibernated) through the end. A resume **before** the planned end changes nothing — the
  wall-clock countdown continues.
- A clock change alone (`WM_TIMECHANGE`) never interrupts: the resume signal
  (`WM_POWERBROADCAST` resume) is raised as a distinct `SystemResumed` event, and the resume
  handler awaits the interrupt before any evaluation.
- Enforcement lives inside the evaluation path itself, not in the event ordering: a due
  evaluation of a Running session whose current leg is older than twice the checkpoint interval
  (60s — no evaluation ran) interrupts at the last durable checkpoint instead of completing.
  Whichever wake-up event wins the race (the OS timer firing on resume, or the resume broadcast),
  sleep is never credited. A clock jump sets a flag that keeps the documented clock-change
  policy (complete at the planned end) for the next evaluation only.
- Interrupted rows are silent by the sound rules (no completion bell), and the completion
  notification is not emitted.
- Paused sessions are unaffected by resume; their clock is held.
- This deliberately supersedes the rejected-suggestion note recorded above: the trade-off is now
  resolved in favor of never crediting sleep, accepting that the tail of an asleep session is not
  credited past its last checkpoint.

## Policy change: midnight split (2026-11-28)

The daily-accounting policy recorded above — *"whole session belongs to local start day"* — is
**repealed**. Credited time is now attributed to each local calendar day the session actually
spanned: a 4-hour session starting 23:59 credits 1 minute to the start day and 3h59m to the next
day, in Today, Reports (weekly buckets, monthly/yearly slices, period comparisons) and streak
qualification.

- `Sessions/SessionDayAttribution.cs` is the single attribution authority. It computes the split at
  read time from the stored UTC facts, so it applies retroactively to all stored sessions with no
  data migration.
- The final active leg `[ResumedAt, EndedAt)` is split exactly. The sealed checkpoint lump
  `[StartedAt, ResumedAt)` is split proportionally within its envelope: exact for sessions that
  never paused (whole-second checkpoints make the lump fill the envelope), approximate for pause
  gaps whose placement is not recoverable from the stored facts. Totals are conserved exactly in
  every case.
- Per-day windows reuse `TodayService.NextDay`, so skipped and ambiguous local midnights (DST)
  follow the same source of truth as the daily views; overlaps are computed on absolute UTC ticks.
- Daily projections also fetch sessions by end instant (`GetEndedBetweenAsync`), so a long session
  started days earlier appears on the later days it spanned. Known bound: a session whose span
  extends past both query envelopes (started before the start-date envelope AND ended after the
  end-instant window) has its middle days omitted from those specific reads; its start-day and
  end-day shares still surface, and any read whose envelope contains a given day recovers that
  day's share.
- Session *counts* (completed Work/Break, started, completion rate) deliberately stay with the
  start day; only credited time follows the clock.

## Manual verification reserved for the user

1. Quit the installed version normally before testing the build, so its global shortcut
   registration and instance lease do not route activation to the old version.
2. In a test PowerShell window, set a fresh disposable data root and launch the Release
   executable. Keep that same terminal/data-root value for each restart:

   ```powershell
   $env:FOCUSKEY_DATA_ROOT = Join-Path $env:TEMP ('FocusKey-manual-' + [guid]::NewGuid().ToString('N'))
   Start-Process 'D:\Focus Key\src\FocusKey.App\bin\Release\net10.0-windows10.0.19041.0\win-x64\FocusKey.exe'
   ```

3. Open Quick Overlay. Adjust Work and Break in five-minute steps. Check that reopening
   restores Settings defaults. Start a session and adjust it while running; elapsed,
   identity and status must remain stable. Check Tab/Shift+Tab, Enter/Space and Esc.
4. Let a Work session run for at least 35 seconds. End only this test process in Task
   Manager. Launch the same executable from the same terminal. The row must remain
   in daily activity as Interrupted with its last saved progress. It must not count as
   a Completed Work session. A kill before the first checkpoint can legitimately have
   zero credited seconds; the durable session row must still be present.
5. In the disposable profile, set Break to one minute. Start it, wait at least 35 seconds,
   kill the test process and reopen after the original deadline. It must be Interrupted,
   credit only saved progress, and emit no startup completion notification. Reopen again
   and check that the row and credited time do not duplicate or change.
6. Browse yesterday and earlier empty/populated days. Check Return to Today, disabled
   future navigation, current-date entry, status labels and Reports current-Week entry.
   Midnight, Light/Dark/contrast and layout checks remain manual acceptance items.
