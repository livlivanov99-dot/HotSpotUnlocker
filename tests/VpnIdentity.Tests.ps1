$ErrorActionPreference = 'Stop'
$source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../src/HotspotHop.App/WindowsBackend.cs'))
$projection = '[ordered]@{ProfileName=[string]$p[0].Name; AdapterId=[string]$a[0].InterfaceGuid} | ConvertTo-Json -Depth 5 -Compress'
if (-not $source.Contains($projection)) { throw 'Expected production identity projection missing' }
$fingerprintMethod = $source.Substring($source.IndexOf('public static async Task<string> FingerprintAsync'))
$fingerprintMethod = $fingerprintMethod.Substring(0,$fingerprintMethod.IndexOf('internal static class LocalState'))
if ($fingerprintMethod.Contains('Get-NetRoute') -or $fingerprintMethod.Contains('InterfaceMetric')) { throw 'VPN route or metric changes must not invalidate physical network identity' }
$project = [scriptblock]::Create($projection)
$a = @([pscustomobject]@{InterfaceGuid='{d01d7348-398c-4084-8dc2-1264f75b7d43}'})
$p = @([pscustomobject]@{Name='POCO hotspot'; NetworkCategory='Public'})
$routes = @('Wi-Fi default'); $metrics = @(20)
$before = & $project
$routes = @('VPN default','VPN split route','Wi-Fi default'); $metrics = @(1,500)
$p[0].NetworkCategory = 'Private'
$duringVpn = & $project
if ($before -ne $duringVpn) { throw 'VPN-only changes invalidated identity' }
Write-Output 'PASS: route additions, metrics and category changes do not change the selected physical profile identity.'
$p[0].Name = 'Other Wi-Fi'
if ($before -eq (& $project)) { throw 'Physical network switch was ignored' }
Write-Output 'PASS: a different selected network profile invalidates identity.'
$p[0].Name = 'POCO hotspot'; $a[0].InterfaceGuid = '{00000000-0000-0000-0000-000000000001}'
if ($before -eq (& $project)) { throw 'Adapter switch was ignored' }
Write-Output 'PASS: a different adapter invalidates identity; no real VPN or network settings modified.'
