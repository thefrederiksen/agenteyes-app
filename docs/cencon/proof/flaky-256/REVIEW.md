# Review Gate - PR #257 (issue #256)

Reviewer: a separate review session (method D7). The code under review was written by another
session; this session read it, ran it, and did not change it.

Head reviewed: 7953255 on branch `flaky-plugin-asset-race`, base `main`.

## Verdict: PASS - no blocking findings

The named cause is real, it is the cause of the reported failure, the fix removes it at the root,
and no product code changed.

## What was read

- Issue #256 (no comments), the PR body, and the full diff against `origin/main`
  (`git diff origin/main...HEAD`): one source file changed, `tests/AgentEyes.Tests/PluginRegistryChannelTests.cs`,
  plus the proof folder. No change under `src/`, `scripts/` or `.github/`.
- `scripts/package-plugin.ps1` (unchanged): it resolves the folder it zips from `$PSScriptRoot\..`, so
  running it in place does zip the repository's own `plugins/<id>/`.
- `tests/AgentEyes.Tests/RepoSource.cs` (`Read` is `File.ReadAllText`, FileShare.Read).
- `tests/AgentEyes.Tests/PublishedPluginAssetTests.cs` (reads `plugins/registry.json`, `plugins/*/plugin.json`
  and `plugins/*/run.ps1` through `RepoSource.Read` only).
- The proof README and both control scripts (`positive-control.ps1`, `read-loop.ps1`).
- Windows PowerShell 5.1's `Microsoft.PowerShell.Archive.psm1` on this machine (UTF-16 file). Line 800 is
  exactly as the PR states: `[System.IO.File]::Open($currentFilePath, FileMode::Open, FileAccess::Read)`
  with no FileShare argument, which .NET resolves to FileShare.None. The claim is verified, not trusted.
- Every `FileShare.None`, `FileStream`, `ZipFile.Open` and `Compress-Archive` reference under `tests/`:
  all the exclusive opens are on temp files the test itself created (AlwaysOn*, StorageSettings,
  MuxLock, CaptureOwnership). The two `ZipFile.Open` writers (UpdateChannelTests, SetupEngineTests)
  write zips into temp directories. No other test opens a repository file in a blocking mode.
- Every caller of `package-plugin.ps1` in the repository: only the test class and the documentation
  (`docs/plugins.md`). No script and no workflow under `.github/workflows` calls it.

## Judgement

**The cause.** Two tests ran the real script in place. Compress-Archive held `plugin.json` with
FileShare.None while `PublishedPluginAssetTests`, a different class that xUnit runs in parallel, read
the same file. Either side can lose. The issue's reported failure (the reader) and the PR's control
failure (Compress-Archive exiting 1) are the two faces of one race.

**The fix.** `StagePackagingRepo` copies the script text and every file under `plugins/<id>/` into a
temp repo and all three packaging tests run from there. The exclusive open now lands only on a copy
that no other test reads. `File.Copy` opens its source with read sharing, so staging never blocks a
concurrent `ReadAllText`. The negative-control test already staged a copy before this PR; the fix
makes the positive tests do the same, which is the right shape rather than a workaround.

**Not a hide.** No Skip, no retry, no timeout change, no collection change, no env-var opt-out. The
same script text and the same plugin files are packaged, the same assertions run against the result,
and `SourcePluginVersion` still reads the repository manifest, so the expectations still track the
real tree.

**The refusal cannot touch release packaging.** `RunPackagePlugin` is a private helper inside the
test class. `scripts/package-plugin.ps1` is byte-for-byte unchanged, `docs/plugins.md` still documents
the manual in-place invocation, and no workflow invokes the script. The refusal fences future TESTS,
not the release path.

**Could the race survive elsewhere?** The sweep above found no other exclusive opener of a repository
file. The audit table in the proof README matches what I found.

## What was run

| Step | Result |
|---|---|
| `dotnet build AgentEyes.sln -c Release` | Build succeeded, 0 Warning(s), 0 Error(s) |
| `PluginRegistryChannelTests` + `PublishedPluginAssetTests` together, x64 dll, 12 runs | 12 of 12 passed (20 tests each run) |
| PR positive control on the new code, `positive-control.ps1 -Runs 5` | 228,951 reader reads, 0 sharing violations, 0 of 5 test runs failed |
| Independent mechanism check: the real `scripts/package-plugin.ps1` run IN PLACE under Windows PowerShell 5.1, 10 times, with `read-loop.ps1` reading the repository `plugin.json` concurrently (output to a scratch folder, not `dist/`) | 1,097 sharing violations seen by the reader; 2 of 10 script runs failed with "being used by another process" |
| `git status` after all of the above | clean - nothing was written into the tree |

The independent check reproduces the old behaviour without rebuilding the old test code: the in-place
script alone is enough to produce the violation from both sides, which is what the two in-place tests
used to do.

## Non-blocking observations

1. The refusal compares `Path.GetFullPath(scriptPath)` against the stamped repo root. A machine whose
   `%TEMP%` sits under the repository would see the staged script refused too. Not the case here nor
   on the CI runner (`RUNNER_TEMP`), and the error message would name the cause.
2. `RunPackagePlugin_ScriptInsideTheRepository_RefusesBeforeZippingAnything` asserts the exception
   and its text; "before zipping anything" is proven by code order (the throw precedes
   `Process.Start`) rather than by an assertion that no zip exists. Acceptable.

## What was not reached

- The original failing CI run is not linked in the issue; neither the PR nor this review has it.
  The mechanism was reproduced deterministically instead.
- Linux and macOS test projects were not run locally; CI covers them and is green on the head.
- Port 7882 was neither bound nor connected to.

## Merge

CI on 7953255: windows, linux, macos and evidence-identity all SUCCESS on the push run and on four
attempts of the pull_request run. Squash-merge follows once CI is green on the head that carries
this review.
