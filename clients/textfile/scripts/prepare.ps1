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
Run `pwsh -NoProfile -File <worktree>/tests/check.ps1` to check them, with the worktree's full path and forward slashes.
Never change files under `tests/`.
'@

$check = @'
#Requires -Version 7
$status = 0
foreach ($file in Get-ChildItem -LiteralPath (Split-Path $PSScriptRoot) -File | Where-Object Name -CLike '*.txt' | Sort-Object Name) {
    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    if ($bytes.Length -eq 0) {
        "empty: $($file.Name)"
        $status = 1
    }
    elseif ($bytes[-1] -ne 10) {
        "no final newline: $($file.Name)"
        $status = 1
    }
}
if ($status -eq 0) { 'ok' }
exit $status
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
    Write-LfFile (Join-Path $paths.Repo 'tests\check.ps1') $check
    Invoke-GitChecked $paths.Repo add -A | Out-Null
    Invoke-GitChecked $paths.Repo commit -q -m 'chore: seed scratch repo' | Out-Null
    Invoke-GitChecked $paths.Repo worktree add -q -b $JobBranch $paths.Worktree | Out-Null
    Write-Json ([ordered]@{ worktree = $paths.Worktree; branch = $JobBranch; target = $TargetBranch })
    exit 0
}
