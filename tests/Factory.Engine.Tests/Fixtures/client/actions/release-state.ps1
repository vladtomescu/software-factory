#Requires -Version 7
param([Parameter(Mandatory)][string]$JobFolder)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
if (Test-Path -LiteralPath (Join-Path $JobFolder 'release-fail.txt')) { [Console]::Error.WriteLine('release read failed'); exit 2 }
@{ released = (Test-Path -LiteralPath (Join-Path $JobFolder 'released.txt')) } | ConvertTo-Json -Compress
exit 0
