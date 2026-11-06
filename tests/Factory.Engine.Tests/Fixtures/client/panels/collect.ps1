#Requires -Version 7
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
@{ items = 3 } | ConvertTo-Json -Compress
