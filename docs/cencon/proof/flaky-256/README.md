# Proof - issue #256: sharing violation on plugins/qa-walk-companion/plugin.json

Base: origin/main 1d1ca69. Machine: Windows 11, .NET SDK 10.0.403 building net8.0.

## The cause

Two tests in `PluginRegistryChannelTests` ran the REAL `scripts/package-plugin.ps1` in place:
`PackagePlugin_GeneratesAZipUrlOnTheConsolidatedRepo` and
`PackagePlugin_TheParentProcessCarriesAPowerShell7ModulePath_StillPackages`. The script resolves the
folder it zips from its own location (`$PSScriptRoot\..`), so it zipped the repository's own
`plugins/qa-walk-companion/`.

The script calls `Compress-Archive`. Windows PowerShell 5.1's
`%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules\Microsoft.PowerShell.Archive\Microsoft.PowerShell.Archive.psm1`,
line 800, opens every input file like this:

    $currentFileStream = [System.IO.File]::Open($currentFilePath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read)

There is no `FileShare` argument, so .NET uses `FileShare.None`. For as long as it copies plugin.json
into the zip, nothing else can open that file. Meanwhile `PublishedPluginAssetTests`, a different
class that xUnit runs in parallel, reads the same repository file through `RepoSource.Read` ->
`File.ReadAllText`, which asks for read access. Whichever gets there second fails:

- the reader fails while Compress-Archive holds the file (the reported failure in PublishedPluginAssetTests);
- Compress-Archive fails while a reader holds it (`package-plugin.ps1 exited 1 ... ZipArchiveHelper : The process cannot access the file ...plugin.json because it is being used by another process`, seen in the control below).

The tests had no reason to touch the repository folder. The negative control in the same class
(`PackagePluginZipUrlCheck_FiresOnAScriptThatStillNamesTheRetiredRepo`) already staged a temp copy;
the two positive tests just never did the same.

## The fix (test code only)

- `StagePackagingRepo(scriptText, pluginId)` builds a throwaway repo, `scripts/package-plugin.ps1` plus a
  copy of every file in `plugins/<id>/`, and returns the staged script path. All three packaging tests
  use it, so Compress-Archive's exclusive open only ever lands on a test's own copy. The positive tests
  still run the real script text over the real plugin files, just copied.
- `RunPackagePlugin` refuses any script path under the repository root and names #256 in the error, so
  the in-place run cannot come back.
- New regression test: `RunPackagePlugin_ScriptInsideTheRepository_RefusesBeforeZippingAnything`.

No `[Skip]`, no retries, no timeout change, no collection change, no env-var opt-out. No coverage is
lost: the same script and the same plugin files get packaged, from a copy.

## Positive control

`positive-control.ps1` (it uses `read-loop.ps1`) forces the overlap. A second process reads the
REPOSITORY's plugin.json with `File.ReadAllText`, the same call RepoSource.Read makes, in a tight loop
while `dotnet test --filter PluginRegistryChannelTests` runs N times. The script fails if the reader
completed zero reads or if a test run printed no summary, so a run that never happened cannot come out
as a pass.

| Run | Reader reads | Sharing violations | Test runs failed | File |
|---|---|---|---|---|
| OLD code, 5 runs | 212,826 | **583** | **3 of 5** | control-old-code.txt |
| NEW code, 5 runs | 221,692 | 0 | 0 of 5 | control-new-code-5runs.txt |
| NEW code, 30 runs | 1,276,293 | 0 | 0 of 30 | control-new-code-30runs.txt |

The failing tests in an old-code run under the reader (a second capture):

    Failed AgentEyes.Tests.PluginRegistryChannelTests.PackagePlugin_GeneratesAZipUrlOnTheConsolidatedRepo
      System.InvalidOperationException : package-plugin.ps1 exited 1. stderr: ZipArchiveHelper : The process
      cannot access the file '<repo>\plugins\qa-walk-companion\plugin.json' because it is being used by another process.
    Failed AgentEyes.Tests.PluginRegistryChannelTests.PackagePlugin_TheParentProcessCarriesAPowerShell7ModulePath_StillPackages
      (same message)

## Expected vs Actual

| Criterion | Expected | Actual |
|---|---|---|
| Cause named with evidence | The holder and its share mode, identified | Compress-Archive, `File.Open(Open, Read)` = FileShare.None (module line 800), started on the repository plugin folder by two in-place PackagePlugin tests. Reproduced from both sides above. |
| No test holds a repository file in a mode that blocks a reader | 0 violations while the suite's packaging tests run | 0 violations in 1,276,293 reads over 30 runs |
| No test writes into the source tree | Packaging output and inputs in temp only | Script staged in temp; `-OutDir` was already temp. Audit below found no write into the tree. |
| Positive control fails on old code | Violations > 0 | 583 violations, 3 of 5 runs failed |
| Same control passes on new code | 0 violations, all runs green | 0 violations, 30 of 30 green |
| Affected classes in a loop | >= 30 iterations, all pass | PluginRegistryChannelTests + PublishedPluginAssetTests together: **30/30** (loop-30-both-classes.txt, 20 tests per run) |
| `dotnet build AgentEyes.sln -c Release` | Build succeeded, 0 errors | Build succeeded, 0 Error(s) |
| `dotnet test AgentEyes.sln -c Release` | Green | AgentEyes.Tests 2729 passed / 16 skipped (opt-in) / 2745; DesktopApp 23/23 (gate-default.txt) |
| Same with `AGENTEYES_FFMPEG_TESTS=1` | Green | AgentEyes.Tests 2748 passed / 1 skipped / 2749; DesktopApp 23/23 (gate-ffmpeg-optin.txt) |

## Audit: every test that opens files under the repository tree

Open modes of the .NET calls used: `File.ReadAllText/ReadAllLines/ReadAllBytes` = FileAccess.Read,
FileShare.Read. `File.OpenRead` = Read, FileShare.Read. `File.Copy` (source) = CopyFileEx, which shares
read. `Directory.GetFiles/EnumerateFiles/Exists` and `File.Exists` open no file handle. None of these
blocks another reader. The one opener that did was Compress-Archive (FileShare.None), and it is gone
from the repository tree.

| Test file | Repository files touched | How | Blocks a reader? | Writes to tree? |
|---|---|---|---|---|
| AgentEyes.Tests/RepoSource.cs (used by all `RepoSource.Read` callers) | any source file | File.ReadAllText | No | No |
| AgentEyes.Tests/CompiledCode.cs | built assemblies under src/*/bin, tests/*/bin | File.OpenRead + PEReader | No | No (the write API names in it are strings it searches IL for) |
| AgentEyes.Tests/PluginRegistryChannelTests.cs | plugins/registry.json, plugins/qa-walk-companion/*, scripts/package-plugin.ps1 | RepoSource.Read; File.Copy into a temp repo; **was: Compress-Archive in place (FileShare.None) - fixed** | No (after fix) | No |
| AgentEyes.Tests/PublishedPluginAssetTests.cs | plugins/registry.json, plugins/*/run.ps1, plugins/*/plugin.json | RepoSource.Read | No | No |
| AgentEyes.Tests/UpdateChannelTests.cs | .github/** | Directory.GetFiles + File.ReadAllText; zips and manifests written to temp | No | No |
| AgentEyes.Tests/ManifestRoundTripTests.cs | test fixtures under the repo (RepoSource.Root/FixtureDir) | Directory.GetFiles + File.ReadAllText; writes to temp | No | No |
| AgentEyes.Tests/ManifestWriterTests.cs | src/** | Directory.EnumerateFiles + RepoSource.Read (write API names are search strings) | No | No |
| AgentEyes.Tests/StopFailureSourceTests.cs | src/** | Directory.EnumerateFiles + File.ReadAllText | No | No |
| AgentEyes.Tests/StopPathTests.cs | src/** | own RepoRoot; Directory.EnumerateFiles + File.ReadAllText | No | No |
| AgentEyes.Tests/AlwaysOnSoundRuleTests.cs | one source file | File.ReadAllLines | No | No |
| AgentEyes.Tests/CameraFrameSizeRealCaptureTests.cs | one source file | File.ReadAllText | No | No |
| AgentEyes.Tests/RepairStepAdmissionTests.cs | one source file | File.ReadAllText | No | No |
| AgentEyes.Tests/CameraComposeTests.cs, CameraFailurePathTests.cs, CameraOverlayStopCopyTests.cs, CameraOverlayUiTests.cs, CaptureClaimOwnershipTests.cs, HudFramingEraseTests.cs, InsetSchematicUiTests.cs, LibraryCoherenceTests.cs, LibraryFlatListTests.cs, LibraryVirtualizationTests.cs, PostRecordingStageTests.cs, PresetEditorLayoutTests.cs, RecordButtonOutsideStopTests.cs, RepairCaptureGuardTests.cs, SessionManifestTests.cs, SessionReadinessTests.cs | src/** source files | RepoSource.Read / MethodBody; CompiledCode; their own writes go to temp dirs | No | No |
| AgentEyes.Tests/ProcessAppLauncherTests.cs | the built test assembly | File.Exists; starts dotnet on it (loader opens it read-shared) | No | No |
| Shared/DesktopAppQuitTests.cs | src/AgentEyes.DesktopApp/*.cs | Directory.GetFiles + File.ReadAllText | No | No |
| Shared/MacBundleTests.cs | assets/AgentEyes.icns, src/AgentEyes.DesktopApp/macOS/Info.plist | File.ReadAllBytes | No | No |
| Shared/OwnedFfmpegTests.cs | src/** | Directory.EnumerateFiles + File.ReadAllLines (the process it starts is ffmpeg on lavfi, not a repo file) | No | No |
| Shared/ReleaseVersionTests.cs | *.csproj / *.props / *.targets | Directory.Enumerate* + File.ReadAllText | No | No |
| Shared/SessionRemedyGuardTests.cs | src/**/*.cs, scripts/**/*.sh, *.ps1 | Directory.EnumerateFiles + File.ReadAllText | No | No |
| AgentEyes.Tests.Linux/DesktopAppPlatformTests.cs | scripts/linux/install.sh | File.ReadAllText; deletes only its own temp dir | No | No |
| AgentEyes.Tests.Mac/MacForeignFfmpegOptionTests.cs | src/AgentEyes.Core/Platform/Mac/** | Directory.GetFiles + File.ReadAllLines | No | No |

How the audit was done: every test file that references `RepoSource`, a `RepoRoot`, or a repository
path was listed, and every `File.*`, `FileStream`, `FileShare`, `Directory.*`, `ZipFile.*`, process
start and `.ps1`/`.sh` reference in it was inspected. The only process that opened a repository file
was the package-plugin.ps1 run fixed here. What this audit does not prove: it is a source review, not
a handle trace of a full run.

## Not proven here

- The original CI run that failed is not linked; the issue was reported by the #174 Developer from one
  opt-in run. The control above reproduces the same exception on the same file deterministically.
- CI results are in the PR.
