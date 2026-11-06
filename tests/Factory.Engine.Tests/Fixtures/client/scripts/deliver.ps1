#Requires -Version 7
param([Parameter(Mandatory)][string]$JobFolder, [Parameter(Mandatory)][string]$Step)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
@{ step = $Step; jobFolder = $JobFolder } | ConvertTo-Json -Compress
exit 0
