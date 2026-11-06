#Requires -Version 7
param([Parameter(Mandatory)][string]$JobFolder)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$code = [int](Get-Content -Raw (Join-Path $JobFolder 'exit.txt')).Trim()
@{ script = 'change-state'; jobFolder = $JobFolder } | ConvertTo-Json -Compress
if ($code -ne 0) { [Console]::Error.WriteLine("change-state exit $code") }
exit $code
