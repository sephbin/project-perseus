# Stop hook: bumps the version and commits/pushes if plugin source changed this session.
#
# PORTABILITY: shared between machines (it is in git), so no absolute paths. The repo
# root comes from the script's own location. Configuration can be overridden per machine
# via the PERSEUS_HOOK_CONFIG environment variable (default: 'Debug 2026').

$ErrorActionPreference = 'Stop'
try {
    $repo = Split-Path -Parent $PSScriptRoot          # .claude\  ->  repo root
    $config = if ($env:PERSEUS_HOOK_CONFIG) { $env:PERSEUS_HOOK_CONFIG } else { 'Debug 2026' }

    $pluginChanges = & git -C $repo status --porcelain -- 'revit_plugin/src/ProjectPerseus' 2>&1
    if ($LASTEXITCODE -ne 0) { Write-Host "[commit-hook] git status failed in $repo"; exit 0 }
    if ([string]::IsNullOrWhiteSpace($pluginChanges)) { exit 0 }

    & powershell -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $repo 'bump-version.ps1')
    if ($LASTEXITCODE -ne 0) { Write-Host '[commit-hook] bump-version failed'; exit 1 }

    & powershell -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $repo 'build-commit.ps1') `
        -RepoRoot $repo `
        -Configuration $config
}
catch {
    Write-Host "[commit-hook] failed: $($_.Exception.Message)"
    exit 0
}
