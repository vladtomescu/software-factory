#Requires -Version 7
# Helpers shared by the client scripts. Dot-source this file after the param block.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

$script:TargetBranch = 'main'
$script:JobBranch = 'job'

function Get-JobPaths {
    param([Parameter(Mandatory)][string]$JobFolder)
    $job = [IO.Path]::GetFullPath($JobFolder)
    [pscustomobject]@{
        Job      = $job
        Repo     = Join-Path $job 'repo'
        Worktree = Join-Path $job 'worktree'
        Change   = Join-Path $job 'change.txt'
        State    = Join-Path $job 'change-state.txt'
    }
}

function Invoke-Git {
    param([Parameter(Mandatory)][string]$Folder, [Parameter(Mandatory, ValueFromRemainingArguments)][string[]]$GitArgs)
    $output = & git -C $Folder @GitArgs 2>&1
    [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = (($output | ForEach-Object { "$_" }) -join "`n").Trim() }
}

function Invoke-GitChecked {
    param([Parameter(Mandatory)][string]$Folder, [Parameter(Mandatory, ValueFromRemainingArguments)][string[]]$GitArgs)
    $result = Invoke-Git -Folder $Folder @GitArgs
    if ($result.ExitCode -ne 0) { throw "git $($GitArgs -join ' ') failed: $($result.Output)" }
    $result.Output
}

# -InputObject keeps a list a list: through the pipeline an empty list prints nothing, and one item loses its brackets.
function Write-Json {
    param([Parameter(Mandatory)]$Value)
    ConvertTo-Json -InputObject $Value -Compress -Depth 6
}

# Runs a script body. A thrown error is an environment failure: message on stderr, exit code 2.
function Invoke-Script {
    param([Parameter(Mandatory)][scriptblock]$Body)
    try {
        & $Body
    }
    catch {
        [Console]::Error.WriteLine($_.Exception.Message)
        exit 2
    }
}
