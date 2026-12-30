#Requires -Version 7.0
# Build a lookup index, never a release verdict. CI supplies a fresh set of TRX files.
param([string]$TestDirectory, [string]$Rid, [string]$OutputPath)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$ledger = Get-Content -Raw -LiteralPath "$repo/docs/traceability.json" | ConvertFrom-Json -AsHashtable
$spec = Get-Content -Raw -LiteralPath "$repo/docs/01-spec-ledger.md"
$rows = Get-Content -LiteralPath "$repo/docs/delivery-verification.md"
$index = [ordered]@{}
$results = @{}
if ($TestDirectory) {
    foreach ($file in Get-ChildItem -LiteralPath $TestDirectory -File -Filter '*.trx') {
        [xml]$trx = Get-Content -Raw -LiteralPath $file.FullName
        $classById = @{}
        foreach ($definition in $trx.TestRun.TestDefinitions.UnitTest) {
            $classById[$definition.id] = $definition.TestMethod.className
        }
        foreach ($test in $trx.TestRun.Results.UnitTestResult) {
            $class = $classById[$test.testId]
            if (!$results.ContainsKey($class)) {
                $results[$class] = @{file=$file.Name; outcomes=@{}}
            } elseif ($results[$class].file -ne $file.Name) {
                throw "Multiple TRX files for $class. Use one clean test run."
            }
            $results[$class].outcomes[$test.outcome]++
        }
    }
    if (!$results.Count) { throw 'No test results found' }
}

function Get-References([string]$Cell) {
    $links = [regex]::Matches($Cell, '\]\(([^()]+)\)')
    if (!$links.Count) { throw "Missing reference in $Cell" }
    foreach ($link in $links) {
        $path = $link.Groups[1].Value
        if ($path -cmatch '^https://github\.com/gua-project/gua/blob/[a-f0-9]{40}/') { $path; continue }
        $item = Get-Item -LiteralPath "$repo/docs/$path" -Force
        $relative = [IO.Path]::GetRelativePath($repo, $item.FullName).Replace('\','/')
        if ($item.PSIsContainer -or $relative.StartsWith('../') -or [IO.Path]::IsPathRooted($relative)) {
            throw "Not a repository file: $path"
        }
        $relative
    }
}

foreach ($row in $rows) {
    if ($row -cnotmatch '^\| [A-Z]+-\d{3} ') { continue }
    $cells = @($row.Trim('|').Split('|') | ForEach-Object { $_.Trim() })
    if ($cells.Count -ne 5 -or !$cells[3] -or !$cells[4]) { throw "Incomplete row: $row" }
    $sources = @(Get-References $cells[1])
    $checks = @(Get-References $cells[2])
    $classes = foreach ($path in $checks) {
        if ($path -cnotmatch '^tests/Gua\.Playtest\.\w+\.Tests/.*\.cs$') { continue }
        # Several test files share a partial class. A file name is not a TRX class.
        $code = Get-Content -Raw -LiteralPath "$repo/$path"
        $namespace = [regex]::Match($code, '(?m)^namespace ([\w.]+);').Groups[1].Value
        $names = [regex]::Matches($code, '(?m)^public (?:sealed |partial )*class (\w+Tests)\b')
        if (!$namespace -or !$names.Count) { throw "Missing test class: $path" }
        foreach ($name in $names) {
            $class = "$namespace.$($name.Groups[1].Value)"
            if ($TestDirectory -and !$results.ContainsKey($class)) { throw "Missing TRX class: $class" }
            $class
        }
    }
    foreach ($id in $cells[0].Split(' ')) {
        if ($index.Contains($id)) { throw "Duplicate requirement: $id" }
        $index[$id] = [ordered]@{
            implementation=$sources; checks=$checks; testClasses=@($classes | Sort-Object -Unique)
            expectation=$cells[3]; evidence=$cells[4].Split(' ')
        }
    }
}
$ids = @([regex]::Matches($spec, '(?m)^### ([A-Z]+-\d{3}) ') | ForEach-Object { $_.Groups[1].Value })
if (!$ids.Count -or ($ids | Group-Object | Where-Object Count -ne 1) -or
    (Compare-Object $ids $ledger.requirements.id -CaseSensitive) -or
    (Compare-Object $ids @($index.Keys) -CaseSensitive)) { throw 'Requirement coverage mismatch' }
foreach ($requirement in $ledger.requirements) {
    $id = $requirement.id
    $at = $requirement.acceptance_test.id
    $issue = $ledger.actual_issue_mapping[$requirement.owner]
    if ($at -cne "AT-$id" -or !$spec.Contains("**$at") -or
        $issue -cnotmatch '^https://github\.com/gua-project/gua(-playtest)?/issues/\d+$') {
        throw "Invalid AT or Issue link: $id"
    }
    $index[$id].owner = $requirement.owner
    $index[$id].issue = $issue
    $index[$id].acceptanceTest = $at
}
if ($OutputPath) {
    $head = git -C $repo rev-parse HEAD
    if ($LASTEXITCODE) { throw 'Cannot determine commit' }
    [ordered]@{head=$head;rid=$Rid;scope='Class totals include unrelated cases and skips. No acceptance verdict.'
        requirements=$index;testResultsByClass=$results} | ConvertTo-Json -Depth 10 |
        Set-Content -LiteralPath $OutputPath -Encoding utf8NoBOM
}
Write-Output "Delivery index: $($ids.Count) requirements, $($results.Count) TRX classes."
