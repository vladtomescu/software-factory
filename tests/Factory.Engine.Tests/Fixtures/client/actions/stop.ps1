#Requires -Version 7
param([Parameter(Mandatory)][string]$JobFolder)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
@{ action = 'stop'; jobFolder = $JobFolder } | ConvertTo-Json -Compress
