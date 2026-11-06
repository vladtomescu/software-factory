#Requires -Version 7
# -Step Sync: makes or amends the one commit from delivery.json, then rebases onto the target branch.
#   Exit 1 when there is nothing to commit or the rebase conflicts (prints {"conflicts": [...]}).
#   A conflict leaves the rebase open with its markers, for the builder. The next Sync finishes that rebase.
# -Step Publish: writes the change to <job folder>/change.txt and prints {"url": "...", "nextStep": "..."}.
param(
    [Parameter(Mandatory)][string]$JobFolder,
    [Parameter(Mandatory)][ValidateSet('Sync', 'Publish')][string]$Step
)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'common.ps1')

function Read-Delivery($Paths) {
    $file = Join-Path $Paths.Job 'delivery.json'
    if (-not (Test-Path $file)) { throw "delivery.json is missing: $file" }
    $delivery = Get-Content -Raw $file | ConvertFrom-Json
    foreach ($field in 'commitMessage', 'changeTitle', 'changeDescription') {
        if (-not $delivery.PSObject.Properties[$field] -or [string]::IsNullOrWhiteSpace($delivery.$field)) { throw "delivery.json has no '$field'." }
    }
    $delivery
}

function Test-TargetMoved($Paths) {
    $base = Invoke-GitChecked $Paths.Worktree merge-base $TargetBranch HEAD
    $tip = Invoke-GitChecked $Paths.Worktree rev-parse $TargetBranch
    $base -ne $tip
}

function Get-UnmergedFiles($Paths) {
    @((Invoke-Git $Paths.Worktree diff --name-only --diff-filter=U).Output -split "`n" | Where-Object { $_ })
}

function Stop-ForConflicts([string[]]$Conflicts) {
    [Console]::Error.WriteLine("Rebase onto $TargetBranch conflicts in: $($Conflicts -join ', ')")
    Write-Json ([ordered]@{ conflicts = $Conflicts })
    exit 1
}

function Complete-OpenRebase($Paths) {
    if (-not (Test-Path (Invoke-GitChecked $Paths.Worktree rev-parse --path-format=absolute --git-path rebase-merge))) { return }
    $marked = @(Get-UnmergedFiles $Paths | Where-Object { Select-String -LiteralPath (Join-Path $Paths.Worktree $_) -Pattern '^<<<<<<< ' -Quiet })
    if ($marked.Count -gt 0) { Stop-ForConflicts $marked }
    Invoke-GitChecked $Paths.Worktree add -A | Out-Null
    Invoke-GitChecked $Paths.Worktree -c core.editor=true rebase --continue | Out-Null
}

Invoke-Script {
    $paths = Get-JobPaths $JobFolder
    if (-not (Test-Path $paths.Worktree)) { throw "The worktree does not exist: $($paths.Worktree)" }
    $delivery = Read-Delivery $paths

    if ($Step -eq 'Sync') {
        Complete-OpenRebase $paths
        $dirty = [bool](Invoke-GitChecked $paths.Worktree status --porcelain)
        $ahead = [int](Invoke-GitChecked $paths.Worktree rev-list --count "$TargetBranch..HEAD")
        if (-not $dirty -and $ahead -eq 0) {
            [Console]::Error.WriteLine('Nothing to deliver: the worktree has no change.')
            Write-Json ([ordered]@{ conflicts = @() })
            exit 1
        }
        Invoke-GitChecked $paths.Worktree add -A | Out-Null
        if ($ahead -gt 0) { Invoke-GitChecked $paths.Worktree commit -q --amend -m $delivery.commitMessage | Out-Null }
        else { Invoke-GitChecked $paths.Worktree commit -q -m $delivery.commitMessage | Out-Null }

        if (Test-TargetMoved $paths) {
            $rebase = Invoke-Git $paths.Worktree rebase $TargetBranch
            if ($rebase.ExitCode -ne 0) { Stop-ForConflicts (Get-UnmergedFiles $paths) }
        }
        $files = @((Invoke-GitChecked $paths.Worktree diff --name-only "$TargetBranch..HEAD") -split "`n" | Where-Object { $_ })
        Write-Json ([ordered]@{ step = 'Sync'; commit = (Invoke-GitChecked $paths.Worktree rev-parse HEAD); files = $files; conflicts = @() })
        exit 0
    }

    $commit = Invoke-GitChecked $paths.Worktree rev-parse HEAD
    $lines = @(
        "Title: $($delivery.changeTitle)"
        "Branch: $JobBranch"
        "Target: $TargetBranch"
        "Commit: $commit"
        ''
        $delivery.changeDescription
    )
    [IO.File]::WriteAllText($paths.Change, ($lines -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
    Write-Json ([ordered]@{
        step     = 'Publish'
        url      = ([Uri]$paths.Change).AbsoluteUri
        nextStep = "Merge it with: git -C `"$($paths.Repo)`" merge --ff-only $JobBranch"
        commit   = $commit
    })
    exit 0
}
