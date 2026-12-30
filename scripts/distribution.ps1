# Helpers for package-smoke.ps1. All outputs stay under its new, private staging directory.
function Add-ArchiveNotices([string]$Directory, [string]$Cache, [string]$Rid) {
    $deps = Get-Content -LiteralPath "$Directory/Gua.Playtest.Cli.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    foreach ($framework in 'Microsoft.NETCore.App','Microsoft.AspNetCore.App') {
        $prefix = "runtimepack.$framework.Runtime.$Rid/"
        $matchesForRid = @($deps.libraries.Keys | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })
        if ($matchesForRid.Count -ne 1) { throw "Missing runtime pack for $framework/$Rid" }
        $pack = $matchesForRid[0].Substring('runtimepack.'.Length).ToLowerInvariant()
        $source = Join-Path $Cache $pack
        foreach ($notice in 'LICENSE.txt','THIRD-PARTY-NOTICES.txt') {
            $file = @(Get-ChildItem -LiteralPath $source -File | Where-Object Name -EQ $notice)
            if ($file.Count -ne 1 -or !$file[0].Length) { throw "Missing $framework $notice" }
            Copy-Item -LiteralPath $file[0].FullName -Destination "$Directory/notices/$framework.$notice"
        }
    }
}

function Get-DistributionHashes([string]$Directory, [string[]]$Files) {
    foreach ($file in ($Files | Sort-Object -CaseSensitive)) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $Directory $file) -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $($file.Replace('\','/'))"
    }
}

function Get-ArchiveHashes([string]$Directory) {
    $files = Get-ChildItem -LiteralPath $Directory -File -Recurse -Force |
        ForEach-Object { [IO.Path]::GetRelativePath($Directory, $_.FullName) } |
        Where-Object { $_ -cne 'SHA256SUMS' }
    Get-DistributionHashes $Directory $files
}

function Assert-Distribution([string]$Command, [string]$Location, [string]$Label) {
    $assemblies = @(Get-ChildItem -LiteralPath $Location -Filter 'Gua.Playtest.Cli.dll' -File -Recurse -Force)
    if ($assemblies.Count -ne 1) { throw 'CLI assembly missing or ambiguous' }
    $dir = $assemblies[0].DirectoryName
    $expected = @('LICENSE','guide/README.md','guide/sample/scenario.json','guide/sample/environment.json',
        'guide/sample/playtest.json','guide/sample/game/main.gd','guide/sample/game/main.tscn','guide/sample/game/project.godot',
        'notices/Gua.LICENSE','notices/GuaQA.LICENSE','notices/Codex.LICENSE','notices/Viewer.LICENSES.txt',
        'notices/Gua.THIRD-PARTY-NOTICES.txt','notices/JsonEverything.LICENSE','notices/YamlDotNet.LICENSE','notices/Humanizer.LICENSE')
    if ($Label -eq 'archive') {
        foreach ($framework in 'Microsoft.NETCore.App','Microsoft.AspNetCore.App') {
            $expected += "notices/$framework.LICENSE.txt","notices/$framework.THIRD-PARTY-NOTICES.txt"
        }
        $actual = Get-ArchiveHashes $dir
        if (Compare-Object (Get-Content -LiteralPath "$dir/SHA256SUMS") $actual -CaseSensitive -SyncWindow 0) {
            throw 'Archive payload changed during extraction'
        }
    }
    foreach ($name in $expected) {
        if (!(Get-Item -LiteralPath (Join-Path $dir $name)).Length) { throw "Empty packaged file $name" }
    }
    $deps = Get-Content -LiteralPath "$dir/Gua.Playtest.Cli.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    $product = @($deps.libraries.Keys | Where-Object { $_ -like 'Gua.Playtest.*' })
    if ($product.Count -ne 7 -or ($product -notlike '*/0.1.0-dev')) { throw 'Inconsistent Playtest versions' }
    $locked = Get-Content -Raw -LiteralPath "$root/src/Gua.Playtest.Cli/packages.lock.json" | ConvertFrom-Json -AsHashtable
    $packages = @($locked.dependencies.'net10.0'.GetEnumerator() | Where-Object { $_.Value.type -in 'Direct','Transitive' } |
        ForEach-Object { "$($_.Key)/$($_.Value.resolved)" })
    $shipped = @($deps.libraries.Keys | Where-Object { $_ -notmatch '^(runtimepack|Gua\.Playtest)\.' })
    if (Compare-Object $packages $shipped) { throw 'Distribution dependencies differ from CLI lock' }
    $versions = & $Command --version --json | ConvertFrom-Json
    if ($LASTEXITCODE -or $versions.version -cne '0.1.0-dev' -or $versions.guaVersion -cne '1.5.5') { throw 'Wrong CLI or Gua version' }

    $sample = Join-Path $dir 'guide/sample'
    $manifest = Join-Path $sample 'playtest.json'
    $validated = Assert-Cli $Command @('validate','--allow-root',$sample,'--project',$manifest) 0 'ProjectValid' -PassThru
    if ($validated.count -ne 2 -or $validated.failed) { throw 'Shipped example did not validate both files' }
    foreach ($file in 'scenario.json','environment.json') {
        Assert-Cli $Command @('format','--check','--allow-root',$sample,(Join-Path $sample $file)) 0 'FormatClean'
    }
    $script:records += [pscustomobject]@{
        operation='distribution'; placement=$Label; version=$versions.version; guaVersion=$versions.guaVersion
        packages=$shipped; runtimePacks=@($deps.libraries.Keys | Where-Object { $_ -like 'runtimepack.*' })
        verifiedFiles=$expected; sample='static-only'
    }
}

function Assert-PackagedEditing([string]$Command, [string]$Label) {
    $directory = (New-Item -ItemType Directory -Path (Join-Path $stage "editing-$Label")).FullName
    $file = Join-Path $directory 'scenario.json'
    $text = Get-Content -Raw -LiteralPath (Join-Path $contractRoot 'scenario.json')
    [IO.File]::WriteAllText($file, "  $text")
    $before = (Get-FileHash -LiteralPath $file).Hash
    $inputArgs = @('--allow-root',$directory,$file)
    Assert-Cli $Command (@('format','--check') + $inputArgs) 2 'FormatRequired'
    if ((Get-FileHash -LiteralPath $file).Hash -ne $before) { throw 'format --check wrote input' }
    Assert-Cli $Command (@('format','--write') + $inputArgs) 0 'Formatted'
    Assert-Cli $Command (@('format','--write') + $inputArgs) 0 'FormatClean'
    Assert-Cli $Command (@('validate','--watch') + $inputArgs) 2 'WatchJsonRequiresJsonLines'
    $start = [Diagnostics.ProcessStartInfo]::new($Command)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($arg in (@('validate','--watch','--jsonl') + $inputArgs)) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stderr = $process.StandardError.ReadToEndAsync()
        $sequence = 0
        foreach ($code in 'Valid','MalformedDocument','Valid','WatchRootUnavailable') {
            $line = $process.StandardOutput.ReadLineAsync()
            if (!$line.Wait(15000)) { throw "Missing watch event $code" }
            $item = $line.Result | ConvertFrom-Json
            $sequence++
            $event = if ($sequence -eq 4) { 'stopped' } else { 'snapshot' }
            if ($item.version -ne 1 -or $item.sequence -ne $sequence -or $item.event -cne $event -or
                $item.result.code -cne $code -or ($code -eq 'Valid' -and $item.result.details.diagnostics.Count)) {
                throw "Unexpected watch event $sequence"
            }
            switch ($sequence) {
                1 { [IO.File]::WriteAllText($file, '{') }
                2 { [IO.File]::WriteAllText($file, $text) }
                3 { Rename-Item -LiteralPath $directory -NewName "closed-$Label" }
            }
        }
        if (!$process.WaitForExit(10000) -or $process.ExitCode -ne 2 -or $stderr.Result.Length -or
            $process.StandardOutput.ReadToEnd().Length) { throw 'Watch stop contract failed' }
        $script:records += [pscustomobject]@{ operation='validate --watch --jsonl'; placement=$Label; snapshots=3; stop='WatchRootUnavailable' }
    }
    finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

function Assert-NuGetConsumer([string]$Feed, [string]$Sample, [string]$Cache) {
    # No project references or fallback to a stale development package. The
    # only external packages available are copies from the locked CLI restore.
    $consumer = (New-Item -ItemType Directory -Path "$stage/consumer").FullName
    $prerequisites = (New-Item -ItemType Directory -Path "$stage/prerequisites").FullName
    $libraries = @('Core','Runner','GuaIntegration','Planners.Codex','Planners.Live')
    foreach ($name in $libraries) {
        Invoke-Dotnet @('pack', "$root/src/Gua.Playtest.$name", '-c','Release','--no-build','-o',$Feed)
    }
    $files = @(Get-ChildItem -LiteralPath $Feed -File -Filter '*.nupkg')
    if ($files.Count -ne 6) { throw 'Unexpected distribution package count' }
    foreach ($file in $files) {
        $zip = [IO.Compression.ZipFile]::OpenRead($file.FullName)
        try {
            $nuspec = @($zip.Entries | Where-Object FullName -Like '*.nuspec')
            if ($nuspec.Count -ne 1 -or !$zip.GetEntry('LICENSE').Length) { throw 'Missing package metadata or license' }
            $reader = [IO.StreamReader]::new($nuspec[0].Open())
            try { [xml]$metadata = $reader.ReadToEnd() } finally { $reader.Dispose() }
            $product = $metadata.package.metadata
            if ($product.version -ne '0.1.0-dev' -or $product.license.InnerText -cne 'MIT' -or
                $product.id -notin (@('Gua.Playtest.Cli') + @($libraries | ForEach-Object { "Gua.Playtest.$_" }))) {
                throw 'Unexpected NuGet product, license or version'
            }
        }
        finally { $zip.Dispose() }
    }
    $locked = Get-Content -Raw -LiteralPath "$root/src/Gua.Playtest.Cli/packages.lock.json" | ConvertFrom-Json -AsHashtable
    foreach ($item in $locked.dependencies.'net10.0'.GetEnumerator()) {
        if ($item.Value.type -notin 'Direct','Transitive') { continue }
        $id = $item.Key.ToLowerInvariant()
        $version = $item.Value.resolved
        $file = Join-Path $Cache "$id/$version/$id.$version.nupkg"
        Copy-Item -LiteralPath $file -Destination $prerequisites
    }
    Set-Content -LiteralPath "$consumer/Directory.Build.props" -Value '<Project />' -Encoding utf8NoBOM
    $refs = foreach ($name in $libraries) {
        '<PackageReference Include="Gua.Playtest.{0}" Version="[0.1.0-dev]" />' -f $name
    }
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings><TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>$($refs -join [Environment]::NewLine)</ItemGroup>
</Project>
"@ | Set-Content -LiteralPath "$consumer/Consumer.csproj" -Encoding utf8NoBOM
    @'
using System.Reflection;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Planners.Codex;
using Gua.Playtest.Planners.Live;
using Gua.Playtest.Runner;

var runner = new ValidationRunner(new ContractValidatorAdapter(new StaticContractValidator([args[0]])));
foreach (var file in new[] { "scenario.json", "environment.json" })
    if ((await runner.ValidateAsync(Path.Combine(args[0], file))).Status != ValidationStatus.Valid)
        throw new InvalidDataException("Library did not admit the distributed example");
foreach (var type in new[] { typeof(StaticContractValidator), typeof(ValidationRunner), typeof(PackageCompatibility),
    typeof(CodexAppServer), typeof(LivePlanner) })
    if (type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] != "0.1.0-dev")
        throw new InvalidDataException("Mismatched Playtest assembly");
PackageCompatibility.CheckNative();
'@ | Set-Content -LiteralPath "$consumer/Program.cs" -Encoding utf8NoBOM
    $projectFile = "$consumer/Consumer.csproj"
    Invoke-Dotnet @('restore',$projectFile,'--packages',"$stage/library-cache",'--source',$Feed,'--source',$prerequisites)
    Invoke-Dotnet @('build',$projectFile,'-c','Release','--no-restore')
    Invoke-Dotnet @("$consumer/bin/Release/net10.0/Consumer.dll",$Sample)
    $script:records += [pscustomobject]@{
        operation='NuGet consumer'; packages=$libraries; version='0.1.0-dev'; validation='scenario + environment'
        scope='Fresh cache, locked local sources, native identity and embedded Viewer metadata. No Planner connection.'
    }
}
