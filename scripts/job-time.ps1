#Requires -Version 7
# Shows per factory job the active time it took, next to the estimate of the issue and the estimate of the spec.
# Active time is agent time (runs.jsonl), testing time and answer time (timeline.jsonl). Waiting time never counts.
# A job without timeline.jsonl still shows its agent time and its estimates. It reads the job folders only.
param(
    [Parameter(Mandatory)][string]$JobsFolder,
    [Parameter(Mandatory)][string]$EstimatesFile,
    [double]$QuestionCapMinutes = 30,
    [double]$TestingFlagHours = 2,
    [switch]$AsObject
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$answerParks = @('Question', 'Command')

function Read-JsonLines([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return @() }
    @([IO.File]::ReadAllLines($Path) | Where-Object { $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json -DateKind Offset })
}

# Merges the intervals first, because review-code and review-security may run at the same time.
function Get-UnionHours([object[]]$Intervals) {
    $total = [TimeSpan]::Zero
    $start = $null
    $end = $null
    foreach ($interval in $Intervals | Sort-Object Start) {
        if ($null -ne $end -and $interval.Start -le $end) {
            if ($interval.End -gt $end) { $end = $interval.End }
            continue
        }
        if ($null -ne $end) { $total += $end - $start }
        $start = $interval.Start
        $end = $interval.End
    }
    if ($null -ne $end) { $total += $end - $start }
    $total.TotalHours
}

# A run's line is written when the run ends, so the run spans the duration before its "at".
function Get-AgentHours([object[]]$Runs) {
    Get-UnionHours @($Runs | ForEach-Object { [pscustomobject]@{ Start = $_.at.AddMilliseconds(-$_.durationMilliseconds); End = $_.at } })
}

# Pairs each action-started line with the next action-stopped line of the same action. A start without a stop counts nothing and raises the flag.
function Get-TestingTime([object[]]$Timeline) {
    $open = @{}
    $hours = 0.0
    $isFlagged = $false
    foreach ($line in $Timeline | Where-Object kind -in 'action-started', 'action-stopped') {
        if ($line.kind -eq 'action-started') {
            if ($open.ContainsKey($line.action)) { $isFlagged = $true }
            $open[$line.action] = $line.at
        }
        elseif ($open.ContainsKey($line.action)) {
            $pairHours = ($line.at - $open[$line.action]).TotalHours
            $open.Remove($line.action)
            $hours += $pairHours
            if ($pairHours -gt $TestingFlagHours) { $isFlagged = $true }
        }
    }
    [pscustomobject]@{ Hours = $hours; IsFlagged = $isFlagged -or $open.Count -gt 0 }
}

# Each stay parked for a question or a command counts up to the cap. A stay that has not ended counts nothing yet.
function Get-AnswerHours([object[]]$Timeline) {
    $cap = [TimeSpan]::FromMinutes($QuestionCapMinutes)
    $hours = 0.0
    $parkedFor = $null
    $since = $null
    foreach ($line in $Timeline | Where-Object kind -EQ 'state') {
        if ($line.parkedFor -eq $parkedFor) { continue }
        if ($null -ne $since) { $hours += [Math]::Min(($line.at - $since).TotalHours, $cap.TotalHours) }
        $parkedFor = $line.parkedFor
        $since = if ($parkedFor -in $answerParks) { $line.at } else { $null }
    }
    $hours
}

function Read-SpecEstimate([string]$JobFolder) {
    $path = Join-Path $JobFolder 'spec.md'
    $text = if (Test-Path -LiteralPath $path) { [IO.File]::ReadAllText($path) } else { '' }
    [pscustomobject]@{
        Size  = if ($text -match '(?m)^SIZE:[ \t]*(XS|S|M|L|XL)[ \t]*\r?$') { $Matches[1] } else { $null }
        Hours = if ($text -match '(?m)^HOURS:[ \t]*(\d+(?:\.\d+)?)[ \t]*\r?$') { [double]$Matches[1] } else { $null }
    }
}

# Each Feedback and each Retry moves the earlier rounds into a numbered folder, so the folders count his corrections. "feedback-images" is no such folder.
function Get-NumberedFolderCount([string]$JobFolder, [string]$Prefix) {
    @(Get-ChildItem -LiteralPath $JobFolder -Directory | Where-Object Name -Match "^$Prefix\d+$").Count
}

$issueEstimates = @{}
foreach ($estimate in Read-JsonLines $EstimatesFile) { $issueEstimates[$estimate.ticket] = [double]$estimate.hours }

$rows = foreach ($folder in Get-ChildItem -LiteralPath $JobsFolder -Directory | Sort-Object Name) {
    $jobFile = Join-Path $folder.FullName 'job.json'
    if (-not (Test-Path -LiteralPath $jobFile)) { continue }
    $job = Get-Content -LiteralPath $jobFile -Raw | ConvertFrom-Json -DateKind Offset
    $runs = Read-JsonLines (Join-Path $folder.FullName 'runs.jsonl')
    $timeline = @(Read-JsonLines (Join-Path $folder.FullName 'timeline.jsonl') | Sort-Object at)
    $spec = Read-SpecEstimate $folder.FullName
    $agentHours = Get-AgentHours $runs
    $testing = Get-TestingTime $timeline
    $answerHours = Get-AnswerHours $timeline
    [pscustomobject]@{
        Ticket        = $job.TicketId
        Station       = $job.Station
        IssueEstimate = $issueEstimates[$job.TicketId]
        SpecSize      = $spec.Size
        SpecEstimate  = $spec.Hours
        AgentHours    = [Math]::Round($agentHours, 2)
        TestingHours  = [Math]::Round($testing.Hours, 2)
        TestingFlag   = $testing.IsFlagged
        AnswerHours   = [Math]::Round($answerHours, 2)
        TotalHours    = [Math]::Round($agentHours + $testing.Hours + $answerHours, 2)
        Rounds        = [int](@($job.Round) + @($runs | ForEach-Object round) + @($timeline | Where-Object kind -EQ 'state' | ForEach-Object round) | Measure-Object -Maximum).Maximum
        Feedbacks     = Get-NumberedFolderCount $folder.FullName 'feedback-'
        Retries       = Get-NumberedFolderCount $folder.FullName 'retry-'
        Rejected      = [bool]$job.PSObject.Properties['IsRejected']?.Value
    }
}

if ($AsObject) { $rows } else { $rows | Format-Table -Property * -AutoSize }
