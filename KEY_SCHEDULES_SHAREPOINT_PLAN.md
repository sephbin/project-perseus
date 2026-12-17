# Key schedules: reading the Excel master safely (plan)

Status: stage 0 DONE 2026-12-16. Stages 1-3 TODO ("soon, not now").

## Why: the 2026-12 incident (SMW Stations West, "KS - ROOM TYPES")

- Mappings store `%USERPROFILE%\Gamuda Berhad\...\Master Room Schedule.xlsx` [`_Push ROOM TYPES`]. That is each
  user's OWN OneDrive-synced copy of a SharePoint file, not one shared file.
- 2026-12-08 14:43 Evan.Zhang (plugin 1.3.157) pressed the old **Export Schedules** button: it deleted and rebuilt
  `_Push ROOM TYPES` with EPPlus and saved the whole workbook outside Excel, once per open model (last model wins;
  one model wrote 1 row). His local copy then diverged from SharePoint: 582/586 rows with an empty Key Name column,
  vs the real 663-row formula sheet everyone else sees.
- Every import on his PC after that read `Row has no 'Key Name' — skipped x582`, then Phase 5 offered every schedule
  row as "not in Excel". He confirmed twice: 2902 rows deleted (2026-12-14 16:45) and 2323 (2026-12-15 17:30),
  across TBY, WMD, BWT, NST, FDK.
- Andrew's import on 2026-12-16 (his copy fine: 663 rows) restored them, but BWT's 579 rows were RE-CREATED as new
  elements: rooms that pointed at the old key rows lost their room type.
- Logs: Evan's zip `perseus-logs-Evan.Zhang-20261216-104456.zip` (work PC Downloads).

## Stage 0: DONE 2026-12-16 (build 1.4.131+)

- Export ribbon button + `commands/ExportKeyScheduleCommand.cs` removed. Export lives in **Manage Schedules ->
  Export…**: selected row only, file chosen in a Save dialog (default Downloads, `<schedule> - <model>.xlsx`),
  asks before replacing a sheet in an existing file, strong warning (default No) if the file is a mapping's
  import workbook, refuses when no row has a Key Name.
- Import (`ImportKeyScheduleCommand`): no Key Name in any Excel row = schedule skipped, nothing imported or deleted,
  reported in the summary. Delete prompt starts with "deletes N of M rows" per schedule + warning when most.
- Help guide updated (django-perseus `help/key-schedules.html`).

## Open follow-ups (people, not code)

- Evan: discard his local OneDrive version of Master Room Schedule.xlsx (check the OneDrive icon / conflict copy
  named with SYD-RW-055) and update the plugin from 1.3.157.
- Check room-type assignments in BWT (rows re-created) and the other four models after the deletions.

## Stage 1: detect a stale / diverged local copy (cheap, no IT)

- Before importing: read the file's OneDrive state (Windows cloud-file attributes: pinned / unpinned / sync error
  via the cloud files API or `attrib`), log row count + header row + file modified time on every read.
- Remember per model + schedule what the last good import saw (row count, key count, file mtime) in
  `%AppData%\ProjectPerseus`; warn when the sheet suddenly has far fewer keys, no keys, or an older mtime.
- Also in `KeyScheduleService.ReadFromExcelEpPlus`: duplicate header names currently overwrite earlier columns
  (later empty "Key Name" would hide the real one) - keep the first non-empty column and warn.
- Onidle / onSync auto-import (`KeyScheduleAutoImporter`) gets the same checks (it never deletes, but it can
  write wrong values).

## Stage 2: read the master from SharePoint with Microsoft Graph

- Delegated permissions only (`Files.Read.All` or `Sites.Read.All`): Perseus reads only what the signed-in user
  can already open. MSAL already in `auth/MsalAuth.cs`; add the Graph scope alongside the server-driven scopes.
- Mapping source becomes a SharePoint URL (share link or drive item); resolve once to driveId + itemId
  (`/shares/{encoded-url}/driveItem`), store those, download `/drives/{d}/items/{i}/content` to a temp file and
  read with EPPlus as now (or use the Excel workbook API `/workbook/worksheets/{name}/usedRange` for values,
  which also returns CALCULATED formula values - avoids EPPlus 4.5 / dynamic-array issues).
- Keep the path option as a fallback for file shares.
- **Cross-tenant catch:** Gamuda's workbook is in Gamuda's tenant; Cox staff are B2B guests. A token from the Cox
  tenant cannot read it. Needs: Perseus Entra app made multi-tenant + Gamuda admin consent (or Gamuda registers
  its own app), and MSAL authority = Gamuda's tenant for that read. Ask Gamuda IT early - slowest step.
  Own-tenant SharePoint needs none of this.
- Manage Schedules: "Pick from SharePoint" (paste link) + a test-read button showing rows / keys found.

## Stage 3: export without touching the master

- Export stays file-based (stage 0). If two-way is ever wanted: write to a SEPARATE sheet / workbook via Graph
  (Excel API, so co-authoring and versions work) and never delete or rebuild the import sheet.
