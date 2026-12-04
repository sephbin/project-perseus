# Perseus UI-responsiveness fixes (from Sharon Zhang's logs)

## Context

Sharon reported Revit hanging with a spinning wheel whenever she moves or resizes the
Revit window, the status bar flashing throughout. Diagnosis from
`perseus-logs-Sharon.Zhang-20261204-101745.zip` (SYD-RW-031, Revit 2026, Perseus
**1.3.506.1**, model `ARC_Dept of Justice_JMT`, 14 add-ins incl. Enscape / Revizto /
Kinship / Rhino.Inside) found **no crashes and no Perseus errors** — but several pieces
of Perseus doing unthrottled work on input-critical threads.

Evidence:

- Her session was quiet all morning until `10:07:54`, when she switched on three marker
  sets (147 marks). `[ViolationOverlay] view area windows: … (model view: yes)` appears
  the same second — the overlay, and its **system-wide mouse hook**, went live. She
  asked for help ten minutes later.
- On 03 Dec the overlay's viewport walk flaps six times in one second
  (`(model view: no)` ⇄ `(model view: yes)` at `15:58:00`) — the child-window walk
  failing and recovering mid-drag, each flip firing a marker hide, a relayout and a log
  write.
- `[Ownership] badge recount`, 268 samples: **median 596 ms, p90 722 ms, max 1491 ms**,
  repeating every 6–12 s — roughly an 8% duty cycle of frozen UI on the DOWL model.
- `[IdAutoAssign] N element(s) wait for the ID index to finish building` climbs to
  **1586** and never drains, on a model logging `0 active rules`.

**Confirmed by test:** Sharon unticked her marker sets; the drag improved but did not
resolve. So the global hook was one of several stacked costs. The remaining always-on
cost is `StatusBadgeController`'s 250 ms timer, which runs on Revit's **main UI thread**
and therefore executes *inside* the modal `SC_MOVE`/`SC_SIZE` loop.

**Outcome wanted:** Perseus stops doing per-frame window work and unbounded UI-thread
scans, so dragging Revit is smooth and the plugin is no longer a plausible suspect in an
add-in-heavy session.

## Decisions taken

- Scope: **all five findings**.
- The `WH_MOUSE_LL` hook is **removed entirely**, not scoped to a thread.
- Work commits **directly on `develop/federator`**.

---

## Change 1 — `ui/StatusBadgeController.cs` + `ui/StatusBadge.cs`

The 250 ms `DispatcherTimer` (`StatusBadgeController.cs:103`) starts once and never
stops. Because the badges are **owned top-level windows positioned in screen coordinates
against Revit's status bar**, a drag moves the bar every frame, so `PlaceBadge`'s rect
comparison never matches and `SetWindowPos` fires on every badge, every tick, against an
owner that is mid-move.

**Do:**

1. **Bail out while the owner is moving.** At the top of `Place()`, `GetWindowRect` on
   `_revit`, compare with the previous tick, and if it changed: store the new rect and
   return without touching any badge. Resume only once the rect has been stable for one
   tick. This removes all per-frame work during a drag — the single highest-value fix.
2. **Cache the status-bar geometry.** Hold `_statusBar`, its `RECT` and the
   `RightClusterLeft` result in statics; re-run `RightClusterLeft` (an `EnumChildWindows`
   over 13 children on her machine) only when the bar handle changes or its `RECT`
   differs. Today it runs 4×/second for the life of the session.
3. **Raise the idle interval to 500 ms.** With (1) and (2) in place the event-driven
   `Place()` calls (`ShowOwnership`, `ShowViolations`, `MarkerSetStore.Changed`) keep it
   responsive to real changes.
4. **`ui/StatusBadge.cs` — close the two gaps the existing dirty-checks leave.**
   `SetColors` (`:82-89`) is already fully guarded and `SetContent` (`:114-124`) is
   mostly guarded, so do **not** rewrite them. The actual per-tick waste is:
   - `ToolTip = tooltip` is assigned **unconditionally before every check** in both
     `SetContent` (`:117`) and `SetIcon` (`:97`) — a WPF `ToolTip` property write 4×/sec.
     Guard it on the string value.
   - `GetPixelSize` (`:126-132`) calls `VisualTreeHelper.GetDpi(this)` on every
     invocation. Cache the DPI and refresh it on `DpiChanged`.

> `StatusBadgeController.Initialize` is called from `OwnershipTracker.OnIdling:76` on
> **every** Idling tick, ahead of all gates. Its internal `if (_ownership != null) return;`
> makes that cheap, so leave it — but `SetActiveDocument` at `:81` is likewise ungated
> and worth a cheap no-change early-out.

---

## Change 2 — `ui/ViolationOverlay.cs`

### 2a. Delete the `WH_MOUSE_LL` hook

`InstallMouseHook()` (`:271`) calls `SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0)`
— **threadId 0 = system-wide**. Every mouse event in every process is dispatched
synchronously to the overlay's STA thread; if that thread is inside its 150 ms tick, all
mouse input on the desktop stalls until `LowLevelHooksTimeout` (300 ms default).

**Remove:** `InstallMouseHook`, `UninstallMouseHook`, `MouseHookCallback`, `InViewport`,
the `_mouseHook` / `_mouseProc` fields, and the `SetWindowsHookEx` /
`UnhookWindowsHookEx` / `CallNextHookEx` / `MSLLHOOKSTRUCT` / `LowLevelMouseProc` /
`WH_MOUSE_LL` / `WM_MBUTTON*` / `WM_MOUSEWHEEL` members of `NativeMethods`. Drop the
calls in `ManageTimer()` (`:343`) and the `Closed` handler (`:172`).

**Replace what it detected:**

- **Middle-drag pan** → poll `GetAsyncKeyState(VK_MBUTTON)` in the existing 150 ms tick.
  `CheckMiddleButtonReleased()` (`:264`) already does this for the release edge;
  generalise it to catch the press edge and call `BeginNavigation()`. Both
  `GetAsyncKeyState` and `VK_MBUTTON` are already declared (`:950`), and
  `ui/MarkerLegendWindow.cs:250` is the existing precedent for polling input rather than
  hooking it.
- **Wheel zoom** → **already covered, no new code.**
  `queue/ViolationScreenPositionEvent.cs:64` compares `UIView.GetZoomCorners()` against
  the previous tick and calls `ViolationOverlayController.SetViewMoving()` →
  `OnViewMoving()` → `BeginNavigation()`.

Behaviour change: suppression starts up to 150 ms late on middle-drag and up to 200 ms
late on wheel, instead of on the input event. Acceptable — markers already fade back in
only after a settle delay.

`ui/ViolationOverlayController.cs` needs **no change**: nothing outside
`MouseHookCallback` reads `_middleDown`, and the overlay's background STA thread
(`:62-85`, `Dispatcher.Run()`) is unaffected.

### 2b. Suppress and skip work during a window move/resize

`SyncPosition()` knows about the *view* being navigated (`_suppressed`) but has no notion
of the Revit frame moving. Add it:

- Track the previous tick's Revit client rect (`pt` / `physW` / `physH` are already
  computed at `:805-812`). If it changed: call `BeginNavigation()`, update the overlay's
  own `Left/Top/Width/Height`, and **return before** `FindViewportScreenRect`,
  `PositionMarkers()` and `UpdateLegendPlacement()`.
- Resume full work once the rect has been stable for one tick, reusing the existing
  `_lastNavTicks` / `SettleMs` path so markers fade back in as they do after a pan.

### 2c. Cache the viewport walk, stop the log flap

- `FindViewportScreenRect()` walks up to 12 child windows with cross-thread
  `ScreenToClient` / `ChildWindowFromPointEx` / `GetClassName` on **every** tick. Cache
  the result against the Revit client rect and the active view; re-walk only when one
  changes (2b already covers the drag case).
- The `_lastClassChain` log (`:890`) fires on every flip. Only log once the chain has
  been stable for ~1 s, so a drag cannot write hundreds of lines.

---

## Change 3 — `ownership/OwnershipScanner.cs` + `ownership/OwnershipTracker.cs`

`CountMine()` (`OwnershipScanner.cs:22-39`) iterates every element in the document
calling `WorksharingUtils.GetCheckoutStatus` per element, not time-sliced, on the UI
thread via `Idling`.

Three things make it fire far more often than the 60 s "periodic" suggests
(`OwnershipTracker.cs:95-96`):
- `_dirty` is set by `OnDocumentChanged` (every committed transaction in **any** doc)
  **and** by `OnViewActivated` (`:60-61`) — so every view switch forces a recount;
- `switched` (a different active document) **bypasses `_minGap` entirely** at `:96` —
  with two models open, as Sharon had on 02–03 Dec, every alt-tab forces a full scan;
- with the panel open it runs the much heavier `Scan()` instead.

**Do:**

1. **Time-slice `CountMine` using `ids/IdIndexMaintainer` as the pattern** — that class
   is the precedent (`IdleBudgetMs = 40`, resumable `IndexBuilder` stepped from
   `OnIdling`, `e.SetRaiseWithoutDelay()` while work remains). This is straightforward
   here because `AllElements(doc).ToElementIds()` (`:32`) already **materialises the
   whole id collection up front**, and the loop's only carried state is `count` — so
   snapshot the list once, then consume it in ≤40 ms slices, publishing the badge count
   only when a pass completes. Common-case per-element cost is a single
   `GetCheckoutStatus`; `ViaWorkset`'s `doc.GetElement` only runs for elements you own.
2. **Abandon a part-finished pass on change**, reusing the existing invalidation signals:
   `revit/DocumentSettle.Epoch(doc)` changing, or `_dirty` being set — the same contract
   `IdIndexMaintainer.Work` uses via `st.BuilderEpoch`.
3. **Make `switched` respect a minimum gap** at `OwnershipTracker.cs:96`. Switching
   document should not bypass the back-off; show a stale count for a moment instead.
4. **Raise `MinGapFloor`** (`:26`) from 2 s to ~10 s — belt-and-braces once sliced.
5. Leave `Scan()` on the existing path: it only runs while `OwnershipForm` is open, where
   the cost is expected and visible, and `OwnershipForm.Push` already avoids rebuilding
   when ownership is unchanged.

> `StatusBadgeController.Initialize` is only ever called from `OwnershipTracker:76`, so
> the `ownership` feature switch disables Changes 1 and 3 together — useful for A/B.

---

## Change 4 — `ids/IdAutoAssignController.cs`

There is a genuine infinite loop here, not just noisy logging:

- `OnDocumentChanged` (`:211`) gates on `IdRulesCache.HasAny`, which is **global** — true
  if *any* open model has rules. Sharon's model has none, so queueing proceeds anyway.
- `ProcessPending` (`:304`) checks `rules == null` but **not** "rules has no *enabled*
  rules". With a non-null, all-disabled ruleset it falls through to
  `IdAssigner.IsIndexReady` (`:309`), which is false forever — because
  `IdIndexMaintainer.OnIdling` returns early at
  `if (rules == null || !rules.Rules.Any(r => r.Enabled)) return;`, so the index is never
  built.
- The `!IsIndexReady` branch then **puts the whole batch straight back** into `_pending`
  via `set.UnionWith(kv.Value)` (`:316`) and logs (`:324`). `Queue` re-raises the event on
  every transaction (`:271`), re-running `ProcessPending`, re-unioning, re-logging.

**Do:**

1. **Guard on enabled rules, per document.** In `ProcessPending`, after fetching `rules`
   (`:303`), treat "no enabled rules and `PerseusId` covers no categories" the same as
   `rules == null`: **drop** the batch rather than re-queue it. Apply the same per-doc
   check in `Queue` (`:237`) so nothing is enqueued in the first place.
2. **Cap and age-out `_pending` / `_fresh`.** Neither has any bound, trim or age-out
   today — the only removal is `Forget(doc)` on document close (`:204`). Add a ceiling
   and drop oldest beyond it.
3. **Throttle the `:324` log** to at most once per N seconds per document instead of once
   per `DocumentChanged` batch.
4. **Worth flagging while in here:** `_pending`, `_fresh`, `_parked`, `_parkedUnplanned`,
   `_waitingForIndex`, `_dependents`, `_projectChanged` are all `Document`-keyed
   dictionaries holding **strong references to `Document`**, cleared only by `Forget`.
   Out of scope for this change, but note it in `.claude_changes.md`.

---

## Files to touch

| File | Change |
|---|---|
| `revit_plugin/src/ProjectPerseus/ui/StatusBadgeController.cs` | 1 — move-aware bail-out, cached bar geometry, 500 ms interval |
| `revit_plugin/src/ProjectPerseus/ui/StatusBadge.cs` | 1 — guard `ToolTip` writes, cache DPI |
| `revit_plugin/src/ProjectPerseus/ui/ViolationOverlay.cs` | 2a/2b/2c — delete hook, poll `VK_MBUTTON`, move/resize suppression, cache viewport walk, throttle log |
| `revit_plugin/src/ProjectPerseus/ownership/OwnershipScanner.cs` | 3 — resumable `CountMine` |
| `revit_plugin/src/ProjectPerseus/ownership/OwnershipTracker.cs` | 3 — drive slices from `Idling`, gate `switched`, raise `MinGapFloor` |
| `revit_plugin/src/ProjectPerseus/ids/IdAutoAssignController.cs` | 4 — per-doc enabled-rules guard, cap `_pending`, throttle log |
| `.claude_changes.md` | one bullet per file, per CLAUDE.md §5 |
| `CLAUDE.md` §6.1 | update the `ui/`, `ownership/`, `ids/` entries describing the mouse hook, the 250 ms badge timer and the ownership recount |

No new files, so no `<Compile Include>` entries needed (CLAUDE.md §6.5).

---

## Verification

**Unit tests.** `ProjectPerseusTests` only covers pure classes (no Revit API), so none of
these are directly testable there. If the move-detection rect comparison is factored into
a small pure helper, add a case; otherwise expect no test changes. Run the suite anyway.

**Build.** A normal Debug build runs `BumpVersion → Build → BuildInstaller`, then
`GitCommit` from the tests project, which consumes `.claude_changes.md` and pushes
(CLAUDE.md §5). Populate that file before building.

**Manual, Revit 2026, a workshared model with marker sets on:**

1. Enable two or three marker sets so the overlay is live with 100+ marks.
2. Drag the Revit window around and resize it from a corner for ~15 s. Expect no input
   stall; markers hidden during the drag, fading back in once it stops.
3. Check `%AppData%\ProjectPerseus\logs\` for that window:
   - **zero or one** `[ViolationOverlay] view area windows:` lines (was 6+/second);
   - no `[Ownership] badge recount took …` line above ~100 ms.
4. Middle-drag pan and wheel-zoom the view — markers must still hide and fade back in,
   slightly later than before (≤150 ms / ≤200 ms).
5. **Two models open**: switch between them repeatedly and confirm no 600 ms stall per
   switch (Change 3.3).
6. Open a model with **no** ID rules, edit a few elements, confirm
   `[IdAutoAssign] … wait for the ID index` no longer accumulates — and that a model
   **with** rules still assigns IDs normally (the important regression risk in Change 4).
7. Open the ownership panel; confirm counts still match before and after a sync.

**A/B if anything still drags.** `%AppData%\ProjectPerseus\disabled_features.txt` with
every name (`violations, ids, highlights, ownership, markers, federator, keyschedules,
collections, graph`) makes Perseus inert. Note the overlay itself is gated by
**`highlights`** (`sync/SyncOrchestrator.cs:106`), not `markers`. If the drag is still bad
with all of them off, the cause is elsewhere in Sharon's add-in stack.

**Rollout.** Sharon is on 1.3.506.1 (30 Nov) and needs the new dev installer. She has no
status-bar eye to hide overlays (`config/OverlayVisibility` landed 02 Dec, after her
build), so the feature-switch file is her only interim workaround.
