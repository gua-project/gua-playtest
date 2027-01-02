#requires -Version 7.2
# Offline regression using synthetic files. Never submit its output.
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot "../artifacts/winget-test-$([guid]::NewGuid())"
$payload = New-Item -ItemType Directory -Path "$root/payload"
$zip = "$root/gua-playtest.zip"
$generator = "$PSScriptRoot/winget.ps1"
function New-Fixture([string]$Version) {
    foreach ($name in 'Gua.Playtest.Cli.exe','LICENSE','coreclr.dll') {
        'fixture' | Set-Content "$payload/$name"
    }
    @{ libraries = @{"Gua.Playtest.Cli/$Version"=@{}}; runtimeTarget = @{name='test/win-x64'} } |
        ConvertTo-Json | Set-Content "$payload/Gua.Playtest.Cli.deps.json"
    Compress-Archive "$payload/*" $zip -Force
    @{rid='win-x64'; archiveSha256=(Get-FileHash $zip).Hash
      checks=@(@{operation='distribution'; placement='archive'; version=$Version})} |
        ConvertTo-Json | Set-Content "$root/evidence.json"
}
function Invoke-WebRequest($Uri, $OutFile) {
    if ($Uri -cne 'https://github.com/gua-project/gua-playtest/releases/download/gua-playtest-v1.2.3/gua-playtest-win-x64.zip') {
        throw "Unexpected URL $Uri"
    }
    if ($badDownload) { 'wrong bytes' | Set-Content $OutFile } else { Copy-Item $zip $OutFile }
}
function Assert-Rejected($Expected, $Tag = 'gua-playtest-v1.2.3') {
    try { & $generator -Stage $root -ReleaseTag $Tag -OutputRoot "$root/rejected" }
    catch {
        if ($_.Exception.Message -cne $Expected -or (Test-Path "$root/rejected")) { throw }
        return
    }
    throw "Expected rejection: $Expected"
}
New-Fixture '1.2.3-dev'
Assert-Rejected 'Release requires a matching stable gua-playtest-vX.Y.Z tag'
New-Fixture '1.2.3'
Assert-Rejected 'Release requires a matching stable gua-playtest-vX.Y.Z tag' 'v1.2.3'
$badDownload = $true
Assert-Rejected 'Published ZIP differs from smoke evidence'
$badDownload = $false
& $generator -Stage $root -ReleaseTag gua-playtest-v1.2.3 -OutputRoot "$root/accepted"
$installer = Get-Content "$root/accepted/manifests/g/Gua/Playtest/1.2.3/Gua.Playtest.installer.yaml" -Raw
foreach ($value in (Get-FileHash $zip).Hash,'PortableCommandAlias: gua-playtest','RelativeFilePath: Gua.Playtest.Cli.exe',
    'InstallerUrl: https://github.com/gua-project/gua-playtest/releases/download/gua-playtest-v1.2.3/gua-playtest-win-x64.zip') {
    if (!$installer.Contains($value)) { throw "Missing $value" }
}
Add-Content $zip 'changed'
Assert-Rejected 'ZIP differs from smoke evidence'
Write-Host 'WinGet offline checks passed'
