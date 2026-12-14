$ErrorActionPreference = 'Stop'
# Execute the exact predicate used by both production adapter lookups under Windows PowerShell.
$sourcePath = Join-Path $PSScriptRoot '../src/HotspotHop.App/WindowsBackend.cs'
$sourceText = [IO.File]::ReadAllText($sourcePath)
$predicate = '[guid]$_.InterfaceGuid -eq [guid]'
if (($sourceText.Split(@($predicate),[StringSplitOptions]::None).Length - 1) -ne 2) { throw 'Both adapter lookups must normalize InterfaceGuid' }
$expected = [guid]'d01d7348-398c-4084-8dc2-1264f75b7d43'
$filter = [scriptblock]::Create($predicate + "'" + $expected.ToString() + "'")
foreach ($value in @('{D01D7348-398C-4084-8DC2-1264F75B7D43}', $expected.ToString(), $expected.ToString().ToUpperInvariant(), $expected)) {
    $adapters = @([pscustomobject]@{InterfaceGuid=$value; ifIndex=7}, [pscustomobject]@{InterfaceGuid='{00000000-0000-0000-0000-000000000001}'; ifIndex=8})
    $found = @($adapters | Where-Object $filter)
    if ($found.Count -ne 1 -or $found[0].ifIndex -ne 7) { throw "Adapter not resolved: $value" }
    Write-Output "PASS: GUID lookup format $($value.GetType().Name): $value"
}
$missing = @([pscustomobject]@{InterfaceGuid=[guid]::Empty} | Where-Object $filter)
if ($missing.Count -ne 0) { throw 'Missing adapter must not match' }
Write-Output 'PASS: missing adapter rejected; no network settings changed.'
