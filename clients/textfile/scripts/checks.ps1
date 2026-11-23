#Requires -Version 7
# The gate. Exit 0 on pass, 1 on failure (a check failed or a protected path he did not allow changed), 2 on an environment failure.
# Prints {"result": "pass|fail", "output": "...", "protectedChanged": [...]}.
param([Parameter(Mandatory)][string]$JobFolder)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'common.ps1')

function Find-Bash {
    $found = Get-Command bash -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { return $found.Source }
    $gitBash = 'C:\Program Files\Git\bin\bash.exe'
    if (Test-Path $gitBash) { return $gitBash }
    throw 'bash was not found, so tests/check.sh cannot run.'
}

Invoke-Script {
    $paths = Get-JobPaths $JobFolder
    if (-not (Test-Path $paths.Worktree)) { throw "The worktree does not exist: $($paths.Worktree)" }

    $config = Get-Content -Raw (Join-Path $PSScriptRoot '..\client.json') | ConvertFrom-Json
    $changed = @(Invoke-GitChecked $paths.Worktree diff --name-only $TargetBranch) + @(Invoke-GitChecked $paths.Worktree ls-files --others --exclude-standard)
    $changed = @($changed | ForEach-Object { $_ -split "`n" } | Where-Object { $_ })
    # The protected paths he allowed for this job on the board pass, each as that exact path.
    $jobFile = Join-Path $paths.Job 'job.json'
    $job = if (Test-Path $jobFile) { Get-Content -Raw $jobFile | ConvertFrom-Json }
    $allowed = @(if ($job -and $job.PSObject.Properties['AllowedProtectedPaths']) { $job.AllowedProtectedPaths })
    $protectedChanged = @($changed | Where-Object { $path = $_; $allowed -notcontains $path -and ($config.protectedPaths | Where-Object { $path.StartsWith($_) }) } | Sort-Object -Unique)

    # A change to tests/check.sh is a protected path change, so the worktree copy is safe to run.
    $text = ((& (Find-Bash) (Join-Path $paths.Worktree 'tests/check.sh').Replace('\', '/') 2>&1) | ForEach-Object { "$_" }) -join "`n"
    $checkExit = $LASTEXITCODE
    $pass = ($checkExit -eq 0) -and ($protectedChanged.Count -eq 0)
    Write-Json ([ordered]@{ result = $pass ? 'pass' : 'fail'; output = $text.Trim(); protectedChanged = $protectedChanged })
    exit ($pass ? 0 : 1)
}
