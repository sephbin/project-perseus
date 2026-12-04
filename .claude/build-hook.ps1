# PostToolUse hook: builds the plugin after a .cs/.csproj edit and feeds the result back.
#
# PORTABILITY: this script is shared between machines (it is in git), so it must not
# contain a single absolute path. The repo root is derived from the script's own
# location and MSBuild is discovered via vswhere. Anything that genuinely differs per
# machine goes in machine.props (gitignored) - see .claude/README.md.

$ErrorActionPreference = 'Stop'
try {
    $repo = Split-Path -Parent $PSScriptRoot          # .claude\  ->  repo root
    $sln  = Join-Path $repo 'revit_plugin\src\ProjectPerseus.sln'

    $j = [Console]::In.ReadToEnd() | ConvertFrom-Json
    $f = if ($j.tool_input.file_path) { $j.tool_input.file_path } else { $j.tool_response.filePath }
    if (-not $f -or $f -notmatch '\.(cs|csproj)$') { exit 0 }

    # Only build when the edited file is inside THIS repo (not a sibling checkout).
    $full = try { [System.IO.Path]::GetFullPath($f) } catch { $f }
    if (-not $full.StartsWith($repo, [StringComparison]::OrdinalIgnoreCase)) { exit 0 }
    if (-not (Test-Path $sln)) { exit 0 }

    # --- Locate MSBuild: machine.props override, then vswhere, then PATH ---
    $msbuild = $null
    $machineProps = Join-Path $repo 'machine.props'
    if (Test-Path $machineProps) {
        $m = Select-String -Path $machineProps -Pattern '<MSBuildExe>(.+?)</MSBuildExe>' | Select-Object -First 1
        if ($m) { $msbuild = $m.Matches[0].Groups[1].Value }
    }
    if (-not $msbuild -or -not (Test-Path $msbuild)) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
        if (Test-Path $vswhere) {
            $msbuild = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild `
                                  -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
        }
    }
    if (-not $msbuild -or -not (Test-Path $msbuild)) {
        $cmd = Get-Command msbuild.exe -ErrorAction SilentlyContinue
        if ($cmd) { $msbuild = $cmd.Source }
    }
    if (-not $msbuild -or -not (Test-Path $msbuild)) {
        @{ hookSpecificOutput = @{ hookEventName = 'PostToolUse'
                                   additionalContext = 'Build skipped: MSBuild not found. Set <MSBuildExe> in machine.props.' } } |
            ConvertTo-Json -Compress
        exit 0
    }

    $out = & $msbuild $sln /p:Configuration=Debug /t:Build /v:minimal 2>&1 |
           Select-Object -Last 15 | Out-String

    @{ hookSpecificOutput = @{ hookEventName = 'PostToolUse'; additionalContext = "MSBuild result:`n$out" } } |
        ConvertTo-Json -Compress
    exit 0
}
catch {
    @{ hookSpecificOutput = @{ hookEventName = 'PostToolUse'
                               additionalContext = "build-hook failed: $($_.Exception.Message)" } } |
        ConvertTo-Json -Compress
    exit 0
}
