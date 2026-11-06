#Requires -Version 7
# Prints {"state": "open|merged|closed", "targetMoved": true|false}.
# <job folder>/change-state.txt holding open, merged or closed sets the state by hand.
# Without it the change is merged once the job branch is part of the target branch.
param([Parameter(Mandatory)][string]$JobFolder)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'common.ps1')

Invoke-Script {
    $paths = Get-JobPaths $JobFolder
    if (-not (Test-Path $paths.Change)) { throw "The job has no change yet: $($paths.Change)" }

    $state = 'open'
    if (Test-Path $paths.State) {
        $state = (Get-Content -Raw $paths.State).Trim().ToLowerInvariant()
        if ($state -notin 'open', 'merged', 'closed') { throw "change-state.txt holds '$state', not open, merged or closed." }
    }
    elseif ((Invoke-Git $paths.Repo merge-base --is-ancestor $JobBranch $TargetBranch).ExitCode -eq 0) {
        $state = 'merged'
    }

    $base = Invoke-GitChecked $paths.Repo merge-base $TargetBranch $JobBranch
    $tip = Invoke-GitChecked $paths.Repo rev-parse $TargetBranch
    Write-Json ([ordered]@{ state = $state; targetMoved = ($base -ne $tip) })
    exit 0
}
