#Requires -Version 7
# Creates the job's scratch git repo and worktree inside the job folder, which the jobs .gitignore covers.
# A job only reaches this script before its spec starts, so a repo found here holds no work and gets rebuilt.
# Prints {"worktree": "<path>", "branch": "job", "target": "main"}.
param([Parameter(Mandatory)][string]$JobFolder)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'common.ps1')

$agents = @'
# Scratch repo

This repo holds plain text files. Each `*.txt` file in the repo root must be non-empty and end with a newline.
Run `tests/check.sh` to check them. Never change files under `tests/`.
'@

$check = @'
#!/usr/bin/env bash
status=0
for file in "$(dirname "$0")"/../*.txt; do
  [ -e "$file" ] || continue
  if [ ! -s "$file" ]; then
    echo "empty: $(basename "$file")"
    status=1
  elif [ -n "$(tail -c 1 "$file")" ]; then
    echo "no final newline: $(basename "$file")"
    status=1
  fi
done
[ "$status" -eq 0 ] && echo "ok"
exit "$status"
'@

function Write-LfFile([string]$Path, [string]$Content) {
    New-Item -ItemType Directory -Force -Path (Split-Path $Path) | Out-Null
    [IO.File]::WriteAllText($Path, ($Content.Trim() -replace "`r`n", "`n") + "`n", [Text.UTF8Encoding]::new($false))
}

Invoke-Script {
    $paths = Get-JobPaths $JobFolder
    foreach ($leftover in $paths.Worktree, $paths.Repo) {
        if (Test-Path $leftover) { Remove-Item -LiteralPath $leftover -Recurse -Force }
    }
    New-Item -ItemType Directory -Force -Path $paths.Repo | Out-Null
    Invoke-GitChecked $paths.Repo init -q -b $TargetBranch | Out-Null
    foreach ($setting in @('user.name=Factory Test', 'user.email=factory@test.invalid', 'core.autocrlf=false')) {
        $key, $value = $setting -split '=', 2
        Invoke-GitChecked $paths.Repo config $key $value | Out-Null
    }
    Write-LfFile (Join-Path $paths.Repo 'AGENTS.md') $agents
    Write-LfFile (Join-Path $paths.Repo 'README.txt') 'Scratch repo for the text-file test client.'
    Write-LfFile (Join-Path $paths.Repo 'tests\check.sh') $check
    Invoke-GitChecked $paths.Repo add -A | Out-Null
    Invoke-GitChecked $paths.Repo commit -q -m 'chore: seed scratch repo' | Out-Null
    Invoke-GitChecked $paths.Repo worktree add -q -b $JobBranch $paths.Worktree | Out-Null
    Write-Json ([ordered]@{ worktree = $paths.Worktree; branch = $JobBranch; target = $TargetBranch })
    exit 0
}
