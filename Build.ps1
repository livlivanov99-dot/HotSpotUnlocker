param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if (-not $SkipTests) {
        & "$env:SystemRoot/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -NonInteractive -File tests/AdapterGuid.Tests.ps1
        if ($LASTEXITCODE -ne 0) { throw 'Adapter GUID tests failed' }
        & "$env:SystemRoot/System32/WindowsPowerShell/v1.0/powershell.exe" -NoProfile -NonInteractive -File tests/VpnIdentity.Tests.ps1
        if ($LASTEXITCODE -ne 0) { throw 'VPN identity tests failed' }
        & dotnet run --project tests/HotspotHop.Tests/HotspotHop.Tests.csproj -c Release
        if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
    }
    & dotnet publish src/HotspotHop.App/HotspotHop.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=false -o portable
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
    Get-FileHash portable/HotSpotUnlocker.exe -Algorithm SHA256
} finally { Pop-Location }
