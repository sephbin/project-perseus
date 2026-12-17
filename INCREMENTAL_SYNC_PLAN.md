# Incremental sync: never lose an edit (plan)

Status 2026-12-17: stage 0 DONE (logging + tests, results below). ROOT CAUSE FOUND AND FIXED (sync/UploadVersion.cs).
Stages 1-6: plan, re-prioritised below in the light of the results.

## Stage 0 results (2026-12-17, dev PC, file-based central, driven by the dev CLI devcli/ + tools/perseus_cli.py)

1. Local save: VersionGUID and NumberOfSaves unchanged.
2. Revit mints a NEW VersionGUID at the FIRST EDIT after an open / sync / reload and keeps it for every later edit until
   the next sync. Sync itself keeps the GUID and adds 1 to NumberOfSaves (also with nothing to send; the reload inside a
   sync adds another 1). GetChangedElements(G) lists only changes AFTER version G, so edits made while the document was
   at G (the current unsynced session) are invisible to a diff from G.
3. ROOT CAUSE of TBY: "Keynoting Settings" edit 10:14:26 (new GUID aefbbfd7, unsynced), full upload 10:15 stamped
   aefbbfd7, signs edited 10:18-10:32 under the same GUID, sync 10:33, incremental at 10:35 diffed from aefbbfd7 = empty.
   Reproduced exactly (diff from the stamped GUID: 0 changes; from the version before the first edit: all 4).
   Fix: sync/UploadVersion.cs: with unsynced edits an upload stamps the last CLEAN version (open / sync / reload);
   verified: the diff then returns all 4. Any upload taken mid-session (ribbon full upload) was affected.
4. VersionGUID and NumberOfSaves are GLOBAL: every local of the same central shows the same GUID + saves for the same
   central version (two locals checked). NumberOfSaves = central save count -> usable as the server's ordering.
5. Incoming changes: the reload inside Sync with Central raises DocumentChanged as a "Reload Latest" transaction
   (TransactionCommitted) inside the sync window, ids included (SyncTrace logs them as incoming). A manual Reload Latest
   leaves the document modified=True.
6. The earlier "first edit didn't mint a GUID" observation was an artefact of a central created in the same session.
7. Not the cause: key schedule writes inside the sync event (old 1.4.97 at work) - many such syncs uploaded fine.

Consequences for the plan: stage 3's per-computer baseline must also follow rule 2 (store the clean version, not the
version at upload time). The journal (stage 2) stays valuable as a second source and for warnings; markers (stage 5)
unchanged. Server ordering by NumberOfSaves (stage 4) is confirmed viable.

## Why: the 2026-12-17 incident (TBY, signs not updated)

Sign 18338859 (and others) edited by Andrew never reached the server until a full upload. From the work PC's Perseus
log (`20261211-220031-...-medusa.log`), journal `journal.0560.txt` and `incremental-dumps\`:

| Time | What happened | Server "last state" after |
|---|---|---|
| 10:12 | Reload Latest | |
| 10:15 | Full upload | `aefbbfd7` (version after the reload) |
| 10:18-10:32 | Signs moved, Audit wrote 3 'Rendered Message' values, component placed + flipped | |
| 10:33 | Sync with Central. Incremental diffed from `aefbbfd7`: **"No changes detected"**, nothing sent | |
| 10:38 | Another user's Perseus uploads (one chunk) | `38c5dc27` = their post-sync version, which already holds Andrew's 10:33 edits |
| 10:42 | Andrew syncs: diff from `38c5dc27` = 130 items, all other people's + 45 worksets, none of his | |

Same shape on 2026-12-15 15:01 (TBY dump with no own edits). Two faults, both permanent until a full upload:

1. **Revit returned an empty change set** (`Document.GetChangedElements(aefbbfd7)`) right after a sync that pushed
   real edits. No other Perseus upload happened 10:12-10:33. Cause unknown: we never logged the to-version.
2. **The baseline is shared and moves on anyone's upload.** `getLatestState` (django-perseus `views.py`) returns the
   `source_state` of the most recently updated Element in the database, so any user's upload (or a full upload of a
   stale model) moves everyone's diff start. A failed / empty upload is skipped over for good by the next uploader.

Also found:
- `Config.LastSyncVersionGuid` is written after every sync (`SyncOrchestrator.cs:925`) and never read; it is one
  value for all models.
- Reload Latest arrives as one committed "Reload Latest" transaction holding everyone else's adds / edits / deletes.
  Perseus treats it as the user's own work: ViolationDetector queued 3341 / 1611 / 2954 actions after the 15-17 Dec
  reloads (the protected-element deletions; detection was switched off because of this), and IdAutoAssign processes
  the reload's elements at once (24,814 on 15 Dec) instead of parking them like the sync path does.
- Background task errors were invisible in the admin (fixed: Server logs, django-perseus 404d998).

## Goals

- An edit synced to central always reaches the server, whoever has Perseus (30 of 30, or 5 of 30 users).
- A missed or failed upload heals on the next sync instead of being skipped for good.
- Out-of-order or stale uploads never overwrite newer data on the server.
- When something is missed, we find out (Server logs), instead of a user noticing wrong signs.

## Concepts

- **Confirmed upload**: the server accepted every chunk of a batch (batch closed, chunks counted). Only a confirmed
  upload moves anything forward on the plugin side.
- **Baseline (per computer, per model)**: the `VersionGUID` of this computer's last confirmed upload of this model.
  The only input `GetChangedElements` accepts. Kept locally, never taken from other users' uploads.
- **Order**: which of two uploads is newer. `NumberOfSaves` (if the stage 0 test shows it is the same on every
  computer for the same central version) and the sync markers (stage 5). The server keeps the newest copy of each
  element and skips older ones.
- **Session change journal**: element ids this Revit session saw change in a model since the last confirmed upload,
  split into *own* (the user's transactions) and *incoming* (Reload Latest, manual or inside Sync with Central).
  Persisted per model so a Revit restart doesn't lose it.
- **Sync markers**: one hidden DataStorage element per Perseus user per model, holding that user's sync count and
  what they had seen of everyone else's. Travels through central, so every local copy sees the same history.

## Stage 0: instrument + test (first)

Plugin logging (kept permanently, file log only):
- At local save, SynchronizingWithCentral (start), every `DocumentChanged` during a sync (count + transaction names,
  even while features ignore it), SynchronizedWithCentral, ReloadingLatest / ReloadedLatest, each upload:
  `VersionGUID`, `NumberOfSaves`, model, user.
- Incremental sync: from-version, to-version, counts created / modified / deleted from Revit, and how many of each
  passed the category filter.

Test (rbk + local Stranger-Perseus, test model with two local copies on this machine):
1. Edit in copy A, save to local: does `NumberOfSaves` / `VersionGUID` change?
2. Sync A. Reload B. Same `NumberOfSaves` + `VersionGUID` in A and B?
3. Does the reload inside Sync with Central raise `DocumentChanged` with the incoming ids?
4. Reproduce 10:35: Reload Latest, record version V, edit, sync, `GetChangedElements(V)`. Empty?
5. Full upload from a copy with unsynced edits: what version does it stamp?

Answers decide: whether `NumberOfSaves` is the order (else markers are), and whether incoming changes can be
captured during syncs. Write them into this file.

## Stage 1: label incoming changes (reload) once, use everywhere

- `revit/DocumentSettle` already tracks the ReloadingLatest -> ReloadedLatest window (and SynchronizingWithCentral).
  Add `IsIncoming(doc)` / an "incoming" flag on the change batch: changes committed inside that window are other
  people's. Do not match the transaction name (localised UI string).
- `violations/ViolationDetector`: ignore incoming changes (they are not this user's actions; the author's own
  Perseus records them). Then switch deletion detection back on.
- `ids/IdAutoAssignController`: incoming ids go to the park path (`QueueFromSync`), never processed at once, so
  Perseus never checks out other people's elements after a manual reload.
- Session change journal (stage 2) takes both own and incoming.

## Stage 2: session change journal

- New `sync/ChangeJournal.cs`: per model (model GUID), sets of ids: own added / modified / deleted, incoming
  added / modified / deleted. Fed from one `DocumentChanged` subscription (no element reads in the event: ids only,
  per CLAUDE.md). Perseus' own writes (transactions named "Perseus: ...") count as own.
- Persisted to `%AppData%\ProjectPerseus\journal\<model guid>.json` at idle (debounced) and on DocumentClosing.
  Stamped with the baseline it starts from: a journal for another baseline is discarded.
- Cleared (up to the ids sent) only after a confirmed upload.
- Only ids; category filtering happens at upload time.

## Stage 3: per-model baseline + confirmed uploads (plugin)

- New `sync/UploadBaseline.cs`: per model `{versionGuid, numberOfSaves, markerSeq, batchId, at}` at
  `%AppData%\ProjectPerseus\baselines\<model guid>.json`. Replaces the unused `Config.LastSyncVersionGuid`
  (remove the setting).
- `IncrementalSyncRunner`: change set = `GetChangedElements(local baseline)` UNION journal ids (own + incoming,
  still present in the model; journal deletions added to the deleted list). Fallback chain when the baseline isn't
  in this computer's history (`baseVersionGUID` exception) or there is no local baseline:
  1. server's newest version for the model (stage 4 endpoint) if it is in this history,
  2. full upload.
- Baseline moves only when `batchclose` confirms (new response: `{"confirmed": true, "chunks": n}` when every chunk
  arrived; see stage 4). Failed / unconfirmed = baseline and journal kept, the next sync re-sends.
- Full upload also confirms and sets the baseline (to the version it stamped).
- Full upload of a model with unsynced edits (`needSaveToCentral` / `IsModified` on a workshared model): offer
  "Sync with Central first?" (default yes). The data would otherwise show local work that isn't in central.

## Stage 4: server: versions, ordering, confirmation (django-perseus)

- Upload header gains `numberOfSaves`, `fromVersion`, `markerUser`, `markerSeq` (stage 5).
- New model `SourceVersion` (source, version_guid, number_of_saves, uploaded_by, batch, from_version, marker_user,
  marker_seq, received_at). One row per confirmed upload.
- `Element.source_saves` (int, null): stamped with the upload's `numberOfSaves`. In `process_crud_queue_fast` and
  `process_delete_queue`: skip an element whose stored `source_saves` is newer than the incoming one (count skipped
  in the task log). Equal = re-send, harmless.
  If stage 0 shows `NumberOfSaves` is NOT global, order by marker vector instead (stage 5) and keep source_saves
  informational.
- `batchClose`: confirmed = batch closed and `tasks_completed == tasks_expected` (or all chunks received). Returns
  `{"confirmed": bool, "chunks": n}`; writes the `SourceVersion` row.
- `getstate` keeps its shape for old plugins; adds `latest` (newest SourceVersion) for the fallback. Old plugins
  keep working unchanged.
- Admin: SourceVersion list per model (who uploaded which version when, gaps highlighted).

## Stage 5: sync markers

- Schema `PerseusSyncMarker` on a hidden DataStorage, ONE per Perseus user per model (owner = that user; nobody else
  edits it, so no checkout conflicts): `user`, `seq` (this user's upload count), `confirmedSeq` (last seq the server
  confirmed), `seen` (other users' seq values in this local copy when written), `versionAtWrite`, `numberOfSaves`.
- Written at idle, only when the user already has unsynced edits (so it never causes an "unsynced changes" prompt of
  its own) and never in the sync event (CLAUDE.md). It then travels with the next Sync with Central. If there are no
  edits there is nothing to upload except incoming, and the marker can wait.
- Upload header carries `markerUser` + `markerSeq`; the server records them on `SourceVersion`.
- Every upload also sends the markers it can see (user -> seq). Server checks: a marker seq visible in central with
  no confirmed upload for it = a lost upload -> Server log warning (+ admin flag). Central versions moving with no
  new marker = someone synced without Perseus (expected on 5-of-30 jobs; logged at info).
- Element count stays tiny (max one per Perseus user per model).

## Stage 6: warnings + backstop

- Plugin, at incremental sync: journal has own changes Revit's change set lacks -> sent anyway (union) AND a warning
  posted to the server log (new small endpoint, or carried in the upload header and logged by the task). This is
  the 10:35 case, now detected and healed.
- Empty change set while central moved by more than this user's own save -> warning.
- Scheduled full upload backstop: batch mode on one machine, e.g. nightly, per model. Needs a decision on which
  machine and models (people, not code).
- Help guide (django-perseus help) for sync: what incremental vs full does, the Server logs page.

## Order of work

0 (instrument + test) -> 1 (reload labelling; violations back on) -> 2 + 3 (journal + local baseline, the actual
fix) -> 4 (server ordering + confirmation; 3 needs its batchclose response, so 3 and 4 ship together) -> 5 (markers)
-> 6 (warnings, backstop). Each stage its own build; plugin and server changes backwards compatible (old plugins keep
the old shared baseline until updated).

## Open questions

- Is `NumberOfSaves` the same for the same central version on every computer? (stage 0)
- Does the reload inside Sync with Central raise `DocumentChanged`? (stage 0)
- Why did `GetChangedElements(aefbbfd7)` come back empty? (stage 0, test 4)
- Journal size on big reloads (24,814 ids on 15 Dec): fine as ids, but persist compactly.
- Old plugins still in use (e.g. 1.3.157 on Evan's PC) keep moving the shared baseline; the server can't stop that,
  but the new per-computer baseline makes it irrelevant for updated users.
- Backstop full upload: which machine, which models, how often.
