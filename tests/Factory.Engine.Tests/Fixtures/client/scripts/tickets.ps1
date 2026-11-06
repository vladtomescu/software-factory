#Requires -Version 7
param([string]$Url)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
if ($Url -eq 'refused') { [Console]::Error.WriteLine('ticket refused'); exit 1 }
if ($Url) { @{ id = '7'; url = $Url; title = 'One ticket' } | ConvertTo-Json -Compress; exit 0 }
ConvertTo-Json -Compress -InputObject @(@{ id = '1'; url = 'https://tracker.test/1'; title = 'First'; startMode = 'auto'; blockersDone = $true })
