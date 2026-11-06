#Requires -Version 7
# Lists the open tickets in ../tickets, or returns the one ticket at -Url (exit 1 when refused).
# A ticket file <id>.md holds a title line "# <title>", optional lines "Start: auto|manual" and
# "Blocked by: <id>[, <id>]", then the text. A file <id>.done marks the ticket as finished.
param([string]$Url)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'common.ps1')

$ticketsFolder = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\tickets'))

function Read-Ticket([IO.FileInfo]$File) {
    $id = $File.BaseName
    $title = $id
    $startMode = 'auto'
    $blockers = @()
    $text = [Collections.Generic.List[string]]::new()
    foreach ($line in [IO.File]::ReadAllLines($File.FullName, [Text.UTF8Encoding]::new($false))) {
        if ($line -match '^#\s+(.+)$' -and $title -eq $id) { $title = $Matches[1].Trim() }
        elseif ($line -match '^Start:\s*(auto|manual)\s*$') { $startMode = $Matches[1] }
        elseif ($line -match '^Blocked by:\s*(.+)$') { $blockers += @($Matches[1] -split '[,\s]+' | Where-Object { $_ }) }
        else { $text.Add($line) }
    }
    $blockersDone = -not ($blockers | Where-Object { -not (Test-Path (Join-Path $ticketsFolder "$_.done")) })
    [ordered]@{
        id           = $id
        url          = ([Uri]$File.FullName).AbsoluteUri
        title        = $title
        text         = ($text -join "`n").Trim()
        startMode    = $startMode
        blockersDone = [bool]$blockersDone
    }
}

Invoke-Script {
    $files = @(Get-ChildItem -LiteralPath $ticketsFolder -Filter '*.md' -File | Sort-Object Name |
        Where-Object { -not (Test-Path (Join-Path $ticketsFolder "$($_.BaseName).done")) })
    if ($Url) {
        $match = $files | Where-Object { ([Uri]$_.FullName).AbsoluteUri -eq $Url -or $_.FullName -eq $Url } | Select-Object -First 1
        if (-not $match) {
            [Console]::Error.WriteLine("Ticket refused: no open ticket at $Url")
            exit 1
        }
        Write-Json (Read-Ticket $match)
        exit 0
    }
    Write-Json -Value @($files | ForEach-Object { Read-Ticket $_ })
    exit 0
}
