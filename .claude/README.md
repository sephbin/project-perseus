# Claude Code settings in this repo — what is shared, what is per-machine

This repo is checked out on more than one computer, on different drives. Settings that
name a path, a drive or a tool install are **per-machine** and must stay out of git;
everything else is shared. Mixing the two is what produces a checkout whose hooks point
at `E:\mydev\...` on a machine that has no `E:` drive.

## The split

| File | Tracked? | Holds |
|---|---|---|
| `.claude/settings.json` | **yes** | Shared, path-free: theme, permissions that are true anywhere |
| `.claude/settings.local.json` | **no** (gitignored) | This machine only: `additionalDirectories`, hooks, machine-specific permissions |
| `.claude/build-hook.ps1` | **yes** | Shared script. Derives the repo root from `$PSScriptRoot`, finds MSBuild via vswhere — no absolute paths |
| `.claude/commit-hook.ps1` | **yes** | Shared script. Same rule |
| `machine.props` | **no** (gitignored) | Per-machine build settings — see `machine.props.sample` in the repo root |

**Rule of thumb:** the *scripts* are shared, the *decision to run them* is per-machine.

## Turning the build + commit hooks on for a machine

The hooks are deliberately not in `settings.json`, so a machine only runs them if it opts
in. To enable them, add this to that machine's `.claude/settings.local.json`:

```json
{
  "hooks": {
    "PostToolUse": [
      {
        "matcher": "Edit|Write",
        "hooks": [
          {
            "type": "command",
            "command": "powershell -NoProfile -ExecutionPolicy Bypass -File \"$env:CLAUDE_PROJECT_DIR\\.claude\\build-hook.ps1\"",
            "shell": "powershell",
            "timeout": 120,
            "statusMessage": "Building ProjectPerseus..."
          }
        ]
      }
    ],
    "Stop": [
      {
        "hooks": [
          {
            "type": "command",
            "command": "powershell -NoProfile -ExecutionPolicy Bypass -File \"$env:CLAUDE_PROJECT_DIR\\.claude\\commit-hook.ps1\"",
            "shell": "powershell",
            "timeout": 60,
            "statusMessage": "Committing plugin changes..."
          }
        ]
      }
    ]
  }
}
```

`$env:CLAUDE_PROJECT_DIR` (the hook runs in PowerShell, so the `env:` prefix is required - a bare `$CLAUDE_PROJECT_DIR` is an empty PowerShell variable) is this checkout's root, so the
same snippet is correct on every machine. `commit-hook.ps1` builds with `Debug 2026` by
default; set the `PERSEUS_HOOK_CONFIG` environment variable to use a different one.

Currently enabled on: the personal (E:) machine. Deliberately **off** on the work machine,
which is used for debugging rather than producing release builds.

## Writing a new hook or script here

Never paste an absolute path. Use `Split-Path -Parent $PSScriptRoot` in a script and
`$env:CLAUDE_PROJECT_DIR` in a hook command. If something genuinely cannot be derived — a
tool's install location — read it from `machine.props` and fall back to a default.

## Plugin runtime settings are already per-machine

Perseus's own user settings (server URL, APS config, marker sets, federator archive,
tokens) live under `%AppData%\ProjectPerseus\` and are never in the repo, so they are
already compartmentalised per computer. Nothing to do there.
