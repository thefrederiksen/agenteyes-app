# Positive control for issue #256.
#
# Forces the overlap the flake needs: while `dotnet test` runs PluginRegistryChannelTests (whose
# PackagePlugin tests start scripts/package-plugin.ps1, i.e. Compress-Archive), a second process reads
# the REPOSITORY's plugins/qa-walk-companion/plugin.json in a tight loop with File.ReadAllText - the
# exact call RepoSource.Read makes for PublishedPluginAssetTests. Every sharing violation that reader
# sees is one PublishedPluginAssetTests would have failed on.
#
# On the OLD code the count is above zero (Compress-Archive opens the repo file FileShare.None).
# On the NEW code the count must be zero, because no test packages the repository folder any more.
#
# A reader that completed no reads at all proves nothing, so the script FAILS when the read count is 0.
#
#   pwsh -NoProfile -File docs\cencon\proof\flaky-256\positive-control.ps1 -Runs 5

param([int] $Runs = 5)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..\..')).Path
$target = Join-Path $repo 'plugins\qa-walk-companion\plugin.json'
if (-not (Test-Path -LiteralPath $target)) { throw "No plugin.json at $target" }

$testDll = Join-Path $repo 'tests\AgentEyes.Tests\bin\x64\Release\net8.0-windows10.0.19041.0\AgentEyes.Tests.dll'
if (-not (Test-Path -LiteralPath $testDll)) { throw "Build first: no test assembly at $testDll" }

$stop = Join-Path ([IO.Path]::GetTempPath()) ("agenteyes-256-stop-" + [Guid]::NewGuid().ToString('N'))
$result = "$stop.result"

$readLoop = Join-Path $PSScriptRoot 'read-loop.ps1'
$proc = Start-Process -FilePath (Get-Process -Id $PID).Path -PassThru -WindowStyle Hidden `
    -ArgumentList @('-NoProfile', '-File', "`"$readLoop`"", '-Target', "`"$target`"",
                    '-StopFile', "`"$stop`"", '-ResultFile', "`"$result`"")
Write-Output "reader pid $($proc.Id) reading $target"

$testFailures = 0
try {
    for ($i = 1; $i -le $Runs; $i++) {
        Write-Output "run $i of $Runs : dotnet test --filter PluginRegistryChannelTests"
        $out = dotnet test $testDll --filter 'FullyQualifiedName~PluginRegistryChannelTests' 2>&1
        $summary = $out | Select-String -Pattern '^(Passed|Failed)!' | Select-Object -Last 1
        if (-not $summary) { throw "dotnet test printed no Passed!/Failed! summary - no tests ran:`n$($out -join "`n")" }
        Write-Output "  $summary"
        if ($LASTEXITCODE -ne 0) { $testFailures++ }
    }
}
finally {
    New-Item -ItemType File -Path $stop | Out-Null
    $proc.WaitForExit(30000) | Out-Null
}
if (-not (Test-Path -LiteralPath $result)) { throw "The reader (pid $($proc.Id), exit $($proc.ExitCode)) wrote no result file." }

$line = Get-Content -LiteralPath $result -Raw
Remove-Item -LiteralPath $stop, $result -Force
Write-Output "READER: $($line.Trim())"
Write-Output "TEST RUNS FAILED: $testFailures of $Runs"

if ($line -notmatch 'reads=(\d+) violations=(\d+)') { throw "Reader wrote no result: $line" }
if ([int]$Matches[1] -eq 0) { throw 'The reader completed zero reads - this run proves nothing.' }
if ([int]$Matches[2] -gt 0) { Write-Output 'RESULT: SHARING VIOLATIONS on the repository plugin.json'; exit 1 }
Write-Output 'RESULT: no sharing violation on the repository plugin.json'
exit 0
