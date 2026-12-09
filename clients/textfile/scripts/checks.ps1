#Requires -Version 7
param([Parameter(Mandatory)][string]$JobFolder)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'common.ps1')

Invoke-Script {
    $paths = Get-JobPaths $JobFolder
    if (-not (Test-Path $paths.Worktree)) { throw "The worktree does not exist: $($paths.Worktree)" }

    $config = Get-Content -Raw (Join-Path $PSScriptRoot '..\client.json') | ConvertFrom-Json
    $changed = @(Invoke-GitChecked $paths.Worktree diff --name-only $TargetBranch) + @(Invoke-GitChecked $paths.Worktree ls-files --others --exclude-standard)
    $changed = @($changed | ForEach-Object { $_ -split "`n" } | Where-Object { $_ })
    $jobFile = Join-Path $paths.Job 'job.json'
    $job = if (Test-Path $jobFile) { Get-Content -Raw $jobFile | ConvertFrom-Json }
    $allowed = @(if ($job -and $job.PSObject.Properties['AllowedProtectedPaths']) { $job.AllowedProtectedPaths })
    $protectedChanged = @($changed | Where-Object { $path = $_; $allowed -notcontains $path -and ($config.protectedPaths | Where-Object { $path.StartsWith($_) }) } | Sort-Object -Unique)

    $text = ((& pwsh -NoProfile -File (Join-Path $paths.Worktree 'tests/check.ps1') 2>&1) | ForEach-Object { "$_" }) -join "`n"
    $checkExit = $LASTEXITCODE
    $pass = ($checkExit -eq 0) -and ($protectedChanged.Count -eq 0)
    Write-Json ([ordered]@{ result = $pass ? 'pass' : 'fail'; output = $text.Trim(); protectedChanged = $protectedChanged })
    exit ($pass ? 0 : 1)
}
