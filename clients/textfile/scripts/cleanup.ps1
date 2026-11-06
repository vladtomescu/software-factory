#Requires -Version 7
# Removes the job's worktree, branch and scratch repo. A merged job also marks its ticket as done.
# Prints {"removed": true, "ticketDone": true|false}.
param([Parameter(Mandatory)][string]$JobFolder)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'common.ps1')

Invoke-Script {
    $paths = Get-JobPaths $JobFolder

    $merged = $false
    if (Test-Path $paths.State) { $merged = (Get-Content -Raw $paths.State).Trim() -eq 'merged' }
    elseif ((Test-Path $paths.Change) -and (Test-Path $paths.Repo)) {
        $merged = (Invoke-Git $paths.Repo merge-base --is-ancestor $JobBranch $TargetBranch).ExitCode -eq 0
    }

    $ticketDone = $false
    $jobFile = Join-Path $paths.Job 'job.json'
    if ($merged -and (Test-Path $jobFile)) {
        $ticketId = (Get-Content -Raw $jobFile | ConvertFrom-Json).ticketId
        if ($ticketId -match '^[\w.-]+$') {
            New-Item -ItemType File -Force -Path (Join-Path $PSScriptRoot "..\tickets\$ticketId.done") | Out-Null
            $ticketDone = $true
        }
    }

    if (Test-Path $paths.Worktree) { Remove-Item -LiteralPath $paths.Worktree -Recurse -Force }
    if (Test-Path $paths.Repo) { Remove-Item -LiteralPath $paths.Repo -Recurse -Force }
    Write-Json ([ordered]@{ removed = $true; ticketDone = $ticketDone })
    exit 0
}
