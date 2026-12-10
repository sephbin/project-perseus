# release-register.ps1
# Groups change lines ("- file.cs: what changed") by the Perseus function they belong to, for the change register
# in the IT release repo's README (dot-sourced by publish-release.ps1). Section names match the "Functions" list in
# that README. Lines that belong to no function go to Stability, Build / installer, Developer notes or Other.
#
# How a line is placed:
#   1. The file names before the first ": " are matched against $RegisterSections[].Files (first file that is not
#      plumbing decides). Plumbing = Plugin.cs, ProjectPerseus.csproj, SyncOrchestrator.cs, ProjectPerseusTests,
#      generate_icons.py, resources/ (they are touched for every feature).
#   2. Otherwise (a sentence, not a file list, or only plumbing) the whole line is matched against .Keywords.
#   3. Otherwise it joins the previous line's section (a commit's lines are usually about one feature).

$RegisterSections = @(
    @{ Name = 'Sync with Central'
       Files = '(^|/)(sync|web|batch)/|syncorchestrator|fullsyncrunner|incrementalsync|pendingedits|queuepoller|autosyncevent|deferredsyncevent|modelguidstorage|resetmodelguid|performfullupload|pullwebedits|syncwarning|syncstatustoast|autosynccountdown|queuewebform|presencepoller|alertpoller|alertnotification|alertsreview|batchprocessor'
       Keywords = 'sync with central|re-sync|upload|model guid|web edits' }
    @{ Name = 'Auto Parameters'
       Files = '(^|/)ids/|idpattern|autovalue|idnumbering|jinjatemplate|assemblyredirects|idrulesdto|autoparameterswindow|editautoparameters|auditids|renumberids|assignidsevent|idpresyncfix|positionorder'
       Keywords = 'auto parameters|id rule|value rule|perseus_id|jinja|template' }
    @{ Name = 'Reference collections'
       Files = '(^|/)collections/|collectionsdto|collectionswindow|showcollections|memberfilter|referencecodec'
       Keywords = 'collection' }
    @{ Name = 'Graph (relationships)'
       Files = '(^|/)graph/|graphedge|rulefilter|relationshipset|graphwindow|edgetypes|setviewsdialog|showgraph|graphtest'
       Keywords = 'graph|relationship|edge type' }
    @{ Name = 'Parameter markers and overlays'
       Files = '(^|/)markers/|markerset|markerlegend|markerpublish|markericons|violationoverlay|labelplacer|overlayvisibility|statusbadge|violationscreenposition'
       Keywords = 'marker|status-bar eye|overlay|legend' }
    @{ Name = 'Violations and Project Rules'
       Files = '(^|/)violations/|violation(detector|poller|listform|highlight|settings)|undoviolation|projectrules|toggleviolation|switchviolation|showviolation'
       Keywords = 'violation|project rules|protected' }
    @{ Name = 'Federator (link changes, family mapping, Link Sync)'
       Files = '(^|/)(federator|mapping|aps)/|federatorwindow|familymapping|linksync|reviewviews|replacement|triagewindow|bakedialog|changerow|changethumbnail|viewimagestore|multipick|badgehitoverlay|transformdialog|addparameterdialog|linkdiff|mappingmath|paramcompat|changefilter|overlayshapes|showfederator|elementchange|comparisonrecord|reviewevent|linksnapshot|linkversion|cloudversion|familymaprule|parammap|mappedfamilydata|noiserules|triagegroup|reviewaction|bakesettings|viewcandidate'
       Keywords = 'federator|link changes|link sync|family mapping|comparison' }
    @{ Name = 'Ownership'
       Files = '(^|/)ownership/|ownershipform|showownership|ownershipsnapshot|ownershipuievent'
       Keywords = 'ownership' }
    @{ Name = 'Parameter naming'
       Files = '(^|/)naming/|parameternaming'
       Keywords = 'parameter naming|naming convention' }
    @{ Name = 'Key schedules'
       Files = 'keyschedule|editfiltersform'
       Keywords = 'key schedule' }
    @{ Name = 'Setup, sign-in and Perseus Web'
       Files = '(^|/)(auth|config)/|pairingsession|openwebhub|aboutcommand|settingsform|opensettings|editsettings|plugininfo|themeiconmanager'
       Keywords = 'perseus web|sign-in|settings' }
    @{ Name = 'Logging and diagnostics'
       Files = '(^|/)logging/|packagelogs|featureswitches|crashtrace'
       Keywords = '\blogs?\b|diagnos' }
    # --- not a Perseus function ---
    @{ Name = 'Stability and performance (whole add-in)'
       Files = '(^|/)revit/|documentsettle|elementnames|codepages'
       Keywords = 'crash|responsive|hang' }
    @{ Name = 'Build, installer and release'
       Files = '\.iss$|packages\.config|bump-version|build-[\w-]*\.ps1|publish-release|release-register|machine\.props|\.gitignore|assemblyinfo|app\.config'
       Keywords = 'stable release|installer' }
    @{ Name = 'Developer notes (not in this repository)'
       Files = 'claude\.md$|_plan\.md$|(^|/)\.claude/'
       Keywords = '$^' }
)
$RegisterOther = 'Other'
$RegisterPlumbing = '(^|/)plugin\.cs$|\.csproj$|syncorchestrator|^projectperseustests$|generate_icons|(^|/)resources/'
# File-name order: specific features before the broad ones (Link Sync before Sync, ViolationOverlay before Violations).
$RegisterFileOrder = @('Developer notes (not in this repository)', 'Build, installer and release',
    'Parameter markers and overlays', 'Graph (relationships)', 'Reference collections', 'Parameter naming', 'Ownership',
    'Federator (link changes, family mapping, Link Sync)', 'Violations and Project Rules', 'Auto Parameters',
    'Key schedules', 'Logging and diagnostics', 'Stability and performance (whole add-in)', 'Sync with Central',
    'Setup, sign-in and Perseus Web')
$RegisterKeywordOrder = @('Federator (link changes, family mapping, Link Sync)', 'Reference collections',
    'Graph (relationships)', 'Parameter markers and overlays', 'Violations and Project Rules', 'Auto Parameters',
    'Parameter naming', 'Ownership', 'Key schedules', 'Sync with Central', 'Setup, sign-in and Perseus Web',
    'Build, installer and release', 'Stability and performance (whole add-in)', 'Logging and diagnostics')

function Get-RegisterSectionByName([string]$name) { $RegisterSections | Where-Object { $_.Name -eq $name } }

# Bare file names ("IdAssigner.cs") -> their folder in the plugin ("ids/idassigner.cs"), from the repo's tracked files,
# so the folder rules above also catch lines that name a file without its folder.
$RegisterFileMap = @{}
function Initialize-RegisterFileMap([string]$repoRoot) {
    $root = 'revit_plugin/src/ProjectPerseus/'
    & git -C $repoRoot ls-files $root | ForEach-Object {
        $rel = $_.Substring($root.Length).ToLower()
        $name = ($rel -split '/')[-1]
        if (-not $RegisterFileMap.ContainsKey($name)) { $RegisterFileMap[$name] = $rel }
    }
}

function Get-RegisterSection([string]$line, [string]$previous) {
    $body = $line -replace '^-\s*', ''
    $prefix = ''
    $i = $body.IndexOf(': ')
    if ($i -gt 0) { $prefix = $body.Substring(0, $i) }
    # A file list is file / folder names joined by , / + "and"; anything else is a sentence.
    $tokens = @([regex]::Matches($prefix, '[\w.\\/*()-]+') | ForEach-Object { $_.Value.Replace('\', '/').Trim('()').ToLower() } |
        Where-Object { $_ -and $_ -ne 'and' })
    $isFileList = $tokens.Count -gt 0 -and -not ($tokens | Where-Object { $_ -notmatch '[./]|^projectperseustests$' })
    if ($isFileList) {
        foreach ($t in $tokens) {
            if ($t -notmatch '/' -and $RegisterFileMap.ContainsKey($t)) { $t = $RegisterFileMap[$t] }
            if ($t -match $RegisterPlumbing) { continue }
            foreach ($n in $RegisterFileOrder) {
                if ($t -match (Get-RegisterSectionByName $n).Files) { return $n }
            }
        }
    }
    $text = $body.ToLower()
    foreach ($n in $RegisterKeywordOrder) {
        if ($text -match (Get-RegisterSectionByName $n).Keywords) { return $n }
    }
    if ($previous) { return $previous }
    return $RegisterOther
}

# Markdown for a list of change lines: one collapsible block per section, in the README's function order.
function Format-RegisterChanges([string[]]$changes) {
    $groups = [ordered]@{}
    foreach ($s in $RegisterSections) { $groups[$s.Name] = New-Object System.Collections.Generic.List[string] }
    $groups[$RegisterOther] = New-Object System.Collections.Generic.List[string]
    $prev = $null
    foreach ($c in $changes) {
        $prev = Get-RegisterSection $c $prev
        $groups[$prev].Add($c)
    }
    $sb = New-Object System.Text.StringBuilder
    foreach ($name in $groups.Keys) {
        $lines = $groups[$name]
        if ($lines.Count -eq 0) { continue }
        [void]$sb.AppendLine("<details><summary><b>$name</b> ($($lines.Count))</summary>")
        [void]$sb.AppendLine('')
        foreach ($l in $lines) { [void]$sb.AppendLine($l) }
        [void]$sb.AppendLine('')
        [void]$sb.AppendLine('</details>')
        [void]$sb.AppendLine('')
    }
    return $sb.ToString().TrimEnd()
}
