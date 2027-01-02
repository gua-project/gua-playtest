#requires -Version 7.2
[CmdletBinding(DefaultParameterSetName='Preview')]
param(
    [Parameter(Mandatory)][string]$Stage,
    [Parameter(Mandatory, ParameterSetName='Preview')][switch]$Preview,
    [Parameter(Mandatory, ParameterSetName='Release')][string]$ReleaseTag,
    [Parameter(Mandatory)][string]$OutputRoot
)
$ErrorActionPreference = 'Stop'
$stagePath = (Resolve-Path -LiteralPath $Stage).Path
$evidence = Get-Content -LiteralPath "$stagePath/evidence.json" -Raw | ConvertFrom-Json
$archive = @($evidence.checks | Where-Object { $_.operation -eq 'distribution' -and $_.placement -eq 'archive' })
if ($evidence.rid -cne 'win-x64' -or $archive.Count -ne 1) { throw 'Expected win-x64 archive smoke evidence' }
$version = $archive[0].version
if ($version -cnotmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-dev)?\z') { throw 'Unexpected CLI version' }
$zip = "$stagePath/gua-playtest.zip"
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
if ($hash -ne $evidence.archiveSha256) { throw 'ZIP differs from smoke evidence' }
$package = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($file in 'Gua.Playtest.Cli.exe','Gua.Playtest.Cli.deps.json','LICENSE','coreclr.dll') {
        if (!$package.GetEntry($file).Length) { throw "Missing archive root file: $file" }
    }
    $reader = [IO.StreamReader]::new($package.GetEntry('Gua.Playtest.Cli.deps.json').Open())
    try { $deps = $reader.ReadToEnd() | ConvertFrom-Json -AsHashtable } finally { $reader.Dispose() }
    if (!$deps.libraries.ContainsKey("Gua.Playtest.Cli/$version") -or !$deps.runtimeTarget.name.EndsWith('/win-x64')) {
        throw 'ZIP version or RID differs from smoke evidence'
    }
} finally { $package.Dispose() }

$repo = 'https://github.com/gua-project/gua-playtest'
if ($PSCmdlet.ParameterSetName -eq 'Release') {
    if ($version.Contains('-') -or $ReleaseTag -cne "gua-playtest-v$version") { throw 'Release requires a matching stable gua-playtest-vX.Y.Z tag' }
    $url = "$repo/releases/download/$ReleaseTag/gua-playtest-win-x64.zip"
    $temp = New-TemporaryFile
    try {
        Invoke-WebRequest -Uri $url -OutFile $temp.FullName
        if ((Get-FileHash -LiteralPath $temp.FullName -Algorithm SHA256).Hash -ne $hash) {
            throw 'Published ZIP differs from smoke evidence'
        }
    } finally { Remove-Item -LiteralPath $temp.FullName }
} else {
    $url = 'https://example.invalid/preview/gua-playtest-win-x64.zip'
}
$id = 'Gua.Playtest'
$dir = Join-Path $OutputRoot "manifests/g/Gua/Playtest/$version"
New-Item -ItemType Directory -Path $dir | Out-Null
function Write-Manifest([string]$Suffix, [string]$Type, [string]$Body) {
    @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.$Type.1.10.0.schema.json
PackageIdentifier: $id
PackageVersion: '$version'
$Body
ManifestType: $Type
ManifestVersion: 1.10.0
"@ | Set-Content -LiteralPath "$dir/$id$Suffix.yaml" -Encoding utf8NoBOM
}
Write-Manifest '' version 'DefaultLocale: en-US'
Write-Manifest '.locale.en-US' defaultLocale @"
PackageLocale: en-US
Publisher: Gua
PublisherUrl: https://github.com/gua-project
PackageName: Gua Playtest
PackageUrl: $repo
License: MIT
LicenseUrl: $repo/blob/main/LICENSE
ShortDescription: Run automated game playtests and replay recorded actions from the command line.
Moniker: gua-playtest
"@
Write-Manifest '.installer' installer @"
InstallerType: zip
NestedInstallerType: portable
NestedInstallerFiles:
- RelativeFilePath: Gua.Playtest.Cli.exe
  PortableCommandAlias: gua-playtest
Commands:
- gua-playtest
Installers:
- Architecture: x64
  InstallerUrl: $url
  InstallerSha256: $hash
"@
& winget validate --manifest $dir
if ($LASTEXITCODE) { throw "winget validate failed ($LASTEXITCODE)" }
Write-Host "Validated $dir ($($PSCmdlet.ParameterSetName), source $($evidence.head))"
