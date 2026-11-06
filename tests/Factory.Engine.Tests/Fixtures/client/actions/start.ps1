#Requires -Version 7
param([Parameter(Mandatory)][string]$JobFolder)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
@{ action = 'start'; jobFolder = $JobFolder } | ConvertTo-Json -Compress
