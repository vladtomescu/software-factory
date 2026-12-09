#Requires -Version 7
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$ticketsFolder = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\tickets'))
foreach ($file in Get-ChildItem -LiteralPath $ticketsFolder -Filter '*.md' -File | Sort-Object Name) {
    $state = if (Test-Path (Join-Path $ticketsFolder "$($file.BaseName).done")) { 'done' } else { 'open' }
    "=== ticket $($file.BaseName) ($state) ==="
    [IO.File]::ReadAllText($file.FullName, [Text.UTF8Encoding]::new($false)).Trim()
    ''
}
