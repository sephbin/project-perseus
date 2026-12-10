# publish-release.ps1
# Publishes a STABLE build (version x.y.z.0) to the IT release repository (Cox-Architecture/ProjectPerseus):
# the plugin source, the installer script, the add-in manifests and the stable installer .exe, nothing else
# (no Django, Grasshopper, tools, plans, dev scripts or Claude notes). IT reviews that repo before deploying.
#
# Called by build-commit.ps1 after a stable build has been committed and pushed. Can also be run by hand:
#   .\publish-release.ps1              # publish the version in AssemblyInfo.cs (must end in .0)
#   .\publish-release.ps1 -DryRun      # list what would be copied + the README entry, change nothing
#   .\publish-release.ps1 -NoPush      # commit + tag in the release repo but don't push
#   .\publish-release.ps1 -Version 1.4.60   # publish that version's installer (e.g. a publish that failed)
#
# Where the release repo is cloned is per-machine: <ReleaseRepo> in machine.props, else ..\ProjectPerseus next
# to this repo. If it isn't there the step is skipped with a message.
#
# The release repo is a MIRROR: files the new release doesn't have are deleted (README.md is kept). Its
# README.md holds the change register: one entry per version, newest first, with the installer's SHA-256,
# the source commit, an optional summary (.release_notes.md in this repo's root, cleared after a publish)
# and every change line from the dev commits since the previous stable release, grouped by Perseus function
# (release-register.ps1). Write .release_notes.md as a short "Highlights" list, one bullet per function.

param(
    [string]$RepoRoot = $PSScriptRoot,
    [string]$ReleaseRepo,
    [string]$Version,                # x.y.z to publish instead of AssemblyInfo's (its installer must exist)
    [switch]$DryRun,
    [switch]$NoPush
)

$ErrorActionPreference = 'Continue'   # 'Stop' turns git's stderr into terminating errors in PS 5.1
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$utf8 = New-Object System.Text.UTF8Encoding($false)

function Say($msg) { Write-Host "[publish-release] $msg" }

. (Join-Path $PSScriptRoot 'release-register.ps1')   # Format-RegisterChanges: change lines grouped by function

# --- What goes to IT: tracked files under these paths (bin/obj are never tracked) -------------------------
$include = @(
    'revit_plugin/src/',
    'revit_plugin/installer/perseus_installer.iss',
    'revit_plugin/manifests/',
    'Json120r3/Bin/net45/',          # vendored Newtonsoft.Json the plugin references by HintPath
    'Json120r3/license.txt',
    'LICENSE',
    'machine.props.sample'
)
$exclude = @(
    '(^|/)CLAUDE\.md$',              # dev assistant notes
    '(^|/)(bin|obj|\.vs|\.claude|packages|TestResults)/',   # build output / tool state (tracked in older commits)
    '\.log$'
)

# --- Version --------------------------------------------------------------------------------------------
$assemblyInfo = Join-Path $RepoRoot 'revit_plugin\src\ProjectPerseus\Properties\AssemblyInfo.cs'
$aiText = [System.IO.File]::ReadAllText($assemblyInfo)
if ($aiText -notmatch '\[assembly: AssemblyVersion\("(\d+)\.(\d+)\.(\d+)\.(\d+)"\)\]') {
    Say "Could not read AssemblyVersion - nothing published."; exit 1
}
$version  = "$($Matches[1]).$($Matches[2]).$($Matches[3])"
if ($Version) { $version = $Version }
elseif ($Matches[4] -ne '0') {
    Say "$version.$($Matches[4]) is a dev build - only stable builds (x.y.z.0) are published."; exit 0
}
$tag = "v$version"

# --- Release repo location (per machine) ----------------------------------------------------------------
# build-commit passes RepoRoot as "...\src\ProjectPerseusTests\..\..\.." (unresolved); Split-Path on that pointed the
# default ..\ProjectPerseus at the wrong folder. Resolve it first.
$RepoRoot = (Resolve-Path $RepoRoot).Path.TrimEnd('\')
if (-not $ReleaseRepo) {
    $props = Join-Path $RepoRoot 'machine.props'
    if (Test-Path $props) {
        $node = ([xml](Get-Content $props -Raw)).SelectSingleNode("//*[local-name()='ReleaseRepo']")
        if ($node -and $node.InnerText.Trim()) { $ReleaseRepo = $node.InnerText.Trim() }
    }
}
if (-not $ReleaseRepo) { $ReleaseRepo = Join-Path (Split-Path $RepoRoot -Parent) 'ProjectPerseus' }
if (-not (Test-Path (Join-Path $ReleaseRepo '.git'))) {
    Say "Release repo not found at '$ReleaseRepo' (set <ReleaseRepo> in machine.props) - skipped."; exit 0
}
$ReleaseRepo = (Resolve-Path $ReleaseRepo).Path
if ($ReleaseRepo.TrimEnd('\') -ieq (Resolve-Path $RepoRoot).Path.TrimEnd('\')) {
    Say "Release repo is this repo - refusing."; exit 1
}

function Git-Dev  { & git -C $RepoRoot @args }
function Git-Rel  { & git -C $ReleaseRepo @args }

# --- Installer ------------------------------------------------------------------------------------------
$installerName = "Install_ProjectPerseus_$version.exe"
$installerSrc  = Join-Path $RepoRoot "revit_plugin\installer\Output\$installerName"
if (-not (Test-Path $installerSrc)) {
    Say "Stable installer $installerName not found (is Inno Setup installed on this machine?) - nothing published."; exit 1
}
$sha256 = (Get-FileHash $installerSrc -Algorithm SHA256).Hash.ToLower()

# Revit versions the installer covers ("#define Map Map + "2021:2021+,...")
$iss = [System.IO.File]::ReadAllText((Join-Path $RepoRoot 'revit_plugin\installer\perseus_installer.iss'))
$mapLines = ($iss -split "`n" | Where-Object { $_ -match '^\s*#define Map Map' }) -join ' '
$years = [regex]::Matches($mapLines, '(\d{4}):') |
    ForEach-Object { [int]$_.Groups[1].Value } | Sort-Object -Unique
$revitRange = if ($years) { "$($years[0])-$($years[-1])" } else { 'see perseus_installer.iss' }

# --- File list ------------------------------------------------------------------------------------------
$files = Git-Dev ls-files | Where-Object {
    $f = $_
    ($include | Where-Object { $f -eq $_ -or ($_.EndsWith('/') -and $f.StartsWith($_)) }) -and
    -not ($exclude | Where-Object { $f -cmatch $_ })    # case-sensitive: bin/ must not hit Json120r3/Bin/
}
$files = @($files | Where-Object { Test-Path (Join-Path $RepoRoot $_) })   # tracked but deleted locally

# --- Change register entry ------------------------------------------------------------------------------
$commit = (Git-Dev rev-parse HEAD).Trim()
$branch = (Git-Dev rev-parse --abbrev-ref HEAD).Trim()
$branchNote = if ($branch -eq 'HEAD') { '' } else { " ($branch)" }
$built = (Git-Dev log -1 --format=%ad --date=short HEAD).Trim()
# Previous stable build commit (subjects are "Build x.y.z.0 [config] STABLE"), excluding HEAD itself.
# The last version in the release repo (newest vX.Y.Z tag) decides; its dev commit is "Build X.Y.Z.0 [...]"
# (releases from before the channel split, e.g. 1.3.157, have no "STABLE" suffix). Without a tag: the newest
# "... STABLE" subject. Subjects only: --grep would also hit commit bodies that mention "STABLE".
$devLog = Git-Dev log HEAD~1 --format='%H|%s' 2>$null
$lastTag = Git-Rel tag --list 'v*' --sort=-v:refname | Where-Object { $_ -ne $tag } | Select-Object -First 1
$prev = $null
if ($lastTag) {
    $pat = '\|\W*Build ' + [regex]::Escape($lastTag.Substring(1)) + '\.0 \['
    $prev = $devLog | Where-Object { $_ -match $pat } | Select-Object -First 1
}
if (-not $prev) {
    $prev = $devLog | Where-Object { $_ -match '\|\W*Build \d+\.\d+\.\d+\.0 \[[^\]]*\] STABLE\s*$' } | Select-Object -First 1
}
$prevVersion = $null; $changes = @()
if ($prev) {
    $prevHash = ($prev -split '\|', 2)[0]
    if ($prev -match 'Build (\d+\.\d+\.\d+)\.0') { $prevVersion = $Matches[1] }
    $seen = @{}
    $changes = Git-Dev log "$prevHash..HEAD" --reverse --format='%B' | ForEach-Object { $_.Trim() } |
        Where-Object { $_ -match '^- \S' -and -not $seen.ContainsKey($_) } |
        ForEach-Object { $seen[$_] = 1; $_ }
}
Initialize-RegisterFileMap $RepoRoot
$notesFile = Join-Path $RepoRoot '.release_notes.md'
$notes = if (Test-Path $notesFile) { ([System.IO.File]::ReadAllText($notesFile)).Trim() } else { '' }

$date = Get-Date -Format 'yyyy-MM-dd'
$entry = New-Object System.Text.StringBuilder
[void]$entry.AppendLine("### $version - $date")
[void]$entry.AppendLine('')
[void]$entry.AppendLine('| | |')
[void]$entry.AppendLine('|---|---|')
[void]$entry.AppendLine("| Installer | ``installer/$installerName`` |")
[void]$entry.AppendLine("| SHA-256 | ``$sha256`` |")
[void]$entry.AppendLine("| Revit | $revitRange |")
[void]$entry.AppendLine("| Built | $built |")
[void]$entry.AppendLine("| Source commit | ``$($commit.Substring(0, 10))``$branchNote |")
[void]$entry.AppendLine("| Git tag | ``$tag`` |")
[void]$entry.AppendLine('')
if ($notes) { [void]$entry.AppendLine($notes); [void]$entry.AppendLine('') }
if (-not $prev) {
    [void]$entry.AppendLine('First release published to this repository.')
} elseif ($changes.Count -eq 0) {
    [void]$entry.AppendLine("No recorded changes since $prevVersion.")
} else {
    # Grouped by Perseus function (release-register.ps1; section names = the README's Functions table).
    [void]$entry.AppendLine("All changes since $prevVersion ($($changes.Count)), grouped by function:")
    [void]$entry.AppendLine('')
    [void]$entry.AppendLine((Format-RegisterChanges $changes))
}
[void]$entry.AppendLine('')
$entryText = $entry.ToString()

if ($DryRun) {
    Say "DRY RUN: $version -> $ReleaseRepo"
    Say "$($files.Count) source files + installer/$installerName"
    $files | ForEach-Object { "    $_" }
    Write-Host ''
    Write-Host $entryText
    exit 0
}

# --- Release repo checks --------------------------------------------------------------------------------
if (Git-Rel tag --list $tag) { Say "$tag already exists in the release repo - skipped."; exit 0 }
if (Git-Rel status --porcelain) {
    Say "Release repo has uncommitted changes - commit or discard them, then run publish-release.ps1."; exit 1
}
$hasCommits = $true
Git-Rel rev-parse --verify HEAD 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) { $hasCommits = $false }
if ($hasCommits) {
    Git-Rel pull --ff-only 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { Say "Warning: 'git pull --ff-only' failed in the release repo (offline / no upstream?) - continuing." }
}

# --- Mirror ---------------------------------------------------------------------------------------------
$keep = @{}
foreach ($f in $files) { $keep[$f.Replace('/', '\').ToLower()] = 1 }
$keep["installer\$installerName".ToLower()] = 1
$keep['readme.md'] = 1

Get-ChildItem $ReleaseRepo -Recurse -File -Force | Where-Object { $_.FullName -notmatch '\\\.git(\\|$)' } | ForEach-Object {
    $rel = $_.FullName.Substring($ReleaseRepo.Length).TrimStart('\').ToLower()
    if (-not $keep.ContainsKey($rel)) { Remove-Item $_.FullName -Force }
}
Get-ChildItem $ReleaseRepo -Recurse -Directory -Force | Where-Object { $_.FullName -notmatch '\\\.git(\\|$)' } |
    Sort-Object { $_.FullName.Length } -Descending |
    Where-Object { -not (Get-ChildItem $_.FullName -Force) } | Remove-Item -Force

foreach ($f in $files) {
    $dst = Join-Path $ReleaseRepo $f
    New-Item -ItemType Directory -Force (Split-Path $dst -Parent) | Out-Null
    Copy-Item (Join-Path $RepoRoot $f) $dst -Force
}
New-Item -ItemType Directory -Force (Join-Path $ReleaseRepo 'installer') | Out-Null
Copy-Item $installerSrc (Join-Path $ReleaseRepo "installer\$installerName") -Force

# --- README: current release + change register ----------------------------------------------------------
$readmePath = Join-Path $ReleaseRepo 'README.md'
$curStart = '<!-- perseus:current:start -->'; $curEnd = '<!-- perseus:current:end -->'
$regMark  = '<!-- perseus:register -->'
if (Test-Path $readmePath) {
    $readme = [System.IO.File]::ReadAllText($readmePath)
} else {
    $readme = @"
# Project Perseus

Project Perseus is a Revit add-in (Revit 2021-2027) that connects Revit models to the Perseus web app. When a user
runs Sync with Central, Perseus works out which elements changed and sends their data to the web app; it also queues
users who sync the same central model at the same time. Alongside that, it adds tools to Revit that use the same server
configuration: parameters filled in by rules, collections and relationships between elements, on-screen markers,
rule violation checks and consultant model comparison.

## Functions

The change register below is grouped by these functions.

| Function | What it does |
|---|---|
| Sync with Central | Queues users syncing the same central model, uploads the elements that changed (a full upload when there is no baseline yet) and applies edits made in the web app. |
| Auto Parameters | Fills parameters from rules set on the server: unique numbered IDs, and values copied or computed from related elements (templates). |
| Reference collections | An owner element holds an ordered list of member elements (for example a sign pack and its signs), with values overridable per instance. |
| Graph (relationships) | Shows and edits relationships between elements: Revit's own (room, host, level, type...) and relationship types configured on the server. |
| Parameter markers and overlays | Rings, icons and labels drawn around elements by parameter value, with a clickable legend; status-bar switches for all Perseus overlays. |
| Violations and Project Rules | Detects protected actions (deleting protected elements, ungrouping, unpinning, unloading links...) and reports them to the web app; Project Rules edits the settings. |
| Federator (link changes, family mapping, Link Sync) | Compares versions of linked consultant models, reviews the changes, maps consultant families to our own and keeps them in step. |
| Ownership | Who has which elements and worksets checked out; status-bar count of your own. |
| Parameter naming | The naming convention for the parameters Perseus creates, and renaming existing ones to match. |
| Key schedules | Imports key schedule rows from Excel with filter rules. |
| Setup, sign-in and Perseus Web | Server settings, sign-in (Entra ID, server accounts or none), browser authorisation for editing server settings, the Perseus Web button. |
| Logging and diagnostics | Session log files, Package Logs (logs, Revit journals and crash events in one zip), feature switches for testing. |

Changes that belong to no single function are listed under Stability and performance, Build, installer and release,
or Developer notes.

$curStart
$curEnd

## What is in this repository

| Path | Contents |
|---|---|
| ``installer/`` | The Inno Setup installer for the current release (per-machine, needs admin). |
| ``revit_plugin/src/`` | Full C# source of the add-in (``ProjectPerseus``) and its unit tests (``ProjectPerseusTests``). |
| ``revit_plugin/installer/perseus_installer.iss`` | The Inno Setup script the installer is compiled from. |
| ``revit_plugin/manifests/`` | Revit ``.addin`` manifests. |
| ``Json120r3/Bin/net45/`` | Vendored Newtonsoft.Json referenced by the project. |

Older releases: every release is a git tag (``v1.2.3``); check it out to get that version's source and installer.

## Deploying

Silent install: ``Install_ProjectPerseus_<version>.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART``.
The installer picks the right build for each installed Revit version.

Verify the download against the SHA-256 in the change register:
``Get-FileHash .\installer\Install_ProjectPerseus_<version>.exe -Algorithm SHA256``

## Building from source

Visual Studio 2022 (or Build Tools) with .NET Framework 4.8, the Revit versions you build for installed, and
NuGet restore. Pass the two switches below so the build does not bump the version or try to commit:

``````
msbuild revit_plugin\src\ProjectPerseus.sln /t:Restore;Build /p:Configuration="Debug 2026" /p:Platform=x64 /p:SkipBumpVersion=true /p:SkipGitCommit=true
``````

## Change register

$regMark
"@
}
$current = @"
$curStart
**Current release: $version** ($date) - ``installer/$installerName``

SHA-256 ``$sha256``
$curEnd
"@
$readme = [regex]::Replace($readme, [regex]::Escape($curStart) + '[\s\S]*?' + [regex]::Escape($curEnd), $current.Replace('$', '$$'))
if ($readme.Contains($regMark)) {
    $readme = $readme.Replace($regMark, "$regMark`r`n`r`n$entryText".TrimEnd() + "`r`n")
} else {
    $readme = $readme.TrimEnd() + "`r`n`r`n## Change register`r`n`r`n$regMark`r`n`r`n$entryText"
}
[System.IO.File]::WriteAllText($readmePath, $readme, $utf8)

# --- Commit, tag, push ----------------------------------------------------------------------------------
$msg = "Perseus $version`n`nStable release from $branch @ $commit`nInstaller SHA-256: $sha256`n"
if ($notes) { $msg += "`n$notes`n" }
$msgFile = [System.IO.Path]::GetTempFileName()
try {
    [System.IO.File]::WriteAllText($msgFile, $msg, $utf8)
    Git-Rel -c core.autocrlf=false add -A     # store files byte-for-byte as copied
    Git-Rel commit -q -F $msgFile
    if ($LASTEXITCODE -ne 0) { Say "git commit failed in the release repo."; exit 1 }
    Git-Rel tag -a $tag -m "Perseus $version"
} finally {
    Remove-Item $msgFile -Force -ErrorAction SilentlyContinue
}

if ($NoPush) {
    Say "Committed + tagged $tag in $ReleaseRepo (not pushed: -NoPush)."
} else {
    Git-Rel push -u origin HEAD
    $pushed = $LASTEXITCODE -eq 0
    Git-Rel push origin $tag
    if (-not $pushed -or $LASTEXITCODE -ne 0) {
        Say "Committed + tagged $tag, but the push failed - push $ReleaseRepo by hand."; exit 1
    }
    Say "Published $version to $ReleaseRepo and pushed."
}

if ($notes) { [System.IO.File]::WriteAllText($notesFile, '', $utf8) }
exit 0
