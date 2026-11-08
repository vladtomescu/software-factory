#Requires -Version 7
param([Parameter(Mandatory)][string]$JobFolder)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$refusal = Join-Path $JobFolder 'merge-refusal.txt'
if (Test-Path -LiteralPath $refusal) { [Console]::Error.WriteLine((Get-Content -Raw -LiteralPath $refusal).Trim()); exit 1 }
Set-Content -LiteralPath (Join-Path $JobFolder 'merged.txt') -Value 'merged'
@{ script = 'merge'; jobFolder = $JobFolder } | ConvertTo-Json -Compress
exit 0
