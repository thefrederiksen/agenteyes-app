# Review Gate - PR #253

Verdict: FAIL

Reviewed implementation head: `be1259f4df8467c9dd29f66ae284c9c07e7c8829`

This review was performed by a separate review session. The implementation review found no defect in
the #251 fix, but the final head did not satisfy the required all-green merge gate.

## Blocking finding

The final head's Linux test job failed in both CI runs triggered by the review commit:

- push run `46223014742`, job `141221727186`;
- pull-request run `46223019161`, job `141221742758`.

Both failed `HeadlessControlServerFramingTests.IsUnframedBody_MethodAndFraming_MatchesTheListenersRule`
during test-class disposal with `System.Net.HttpListenerException: Address already in use`, from
`HttpListener.Close` through `HeadlessControlServer.Dispose`. The Linux job then skipped every later
step. This is the already-open flake tracked by issue #174, not a behavior introduced by PR #253, but
the harm here is concrete: the exact PR head has two red required checks and therefore cannot meet the
explicit all-green merge condition. Re-running until it clears would hide the flake rather than fix or
delete it, so this review does not authorize a merge.

## Judgment

The named cause is real and accounts for the observed CI failure. In Actions run `46203233650`,
job `141159958801`, the named test ran for three seconds and then failed with
`UnauthorizedAccessException: Access to the path 'screen.jpg' is denied.` The stack ends in
`FileSystem.RemoveDirectoryRecursive` called by `PreviewTapTests.Dispose()` at line 35. The old
test released its deliberately wedged publisher with `stalled.Set()` and returned without waiting
for that publisher. `PreviewTap.Dispose()` had already requested frame removal. Once released, the
publisher therefore entered the removal path while xUnit entered the test class's recursive
directory deletion. Those are two concurrent deletes of `screen.jpg`, which is the failure Actions
recorded.

The fix removes that race at the test lifecycle boundary. The affected test now drains all input
before disposal, so a late offer cannot recreate the frame after removal; after releasing the
publisher it waits for the publisher thread to end and asserts the frame is absent. The two other
tests that release a stalled publisher also wait for that thread before returning. The wait is not a
retry and does not turn a failed operation into success: if the publisher does not end within the
test's bound, the assertion fails. No test is skipped, serialized, retried, or disabled by an
environment variable.

The production-code member `PreviewTap.WaitForPublisherToEnd` is acceptable here. It is internal,
adds no state, and only joins the existing publisher thread when a test calls it. A repository-wide
reference search found calls only in `PreviewTapTests`; no production path calls it, so recording
start, publishing, stop, success reporting, and the bounded production `Dispose()` behavior are
unchanged. In particular, a genuinely wedged publisher still cannot strand a recording stop.

I found no surviving instance of this same race. `PreviewTapTests` is the only test class that
constructs `PreviewTap` directly, and its three `stalled.Set()` release sites now wait for the
publisher to end. The other test release sites named `stalled.Set()` either stop/join their worker
or inject work that does not touch the teardown directory. This is a source-scope conclusion, not a
claim that every possible background writer in the suite was dynamically exercised.

## Independent evidence

- `dotnet build AgentEyes.sln -c Release`: exit 0, `Build succeeded.`, 0 errors. The first clean
  review build reported 25 warnings in unrelated existing files.
- The x64 DLL at
  `tests/AgentEyes.Tests/bin/x64/Release/net8.0-windows10.0.19041.0/AgentEyes.Tests.dll` was run ten
  times with `FullyQualifiedName~AgentEyes.Tests.PreviewTapTests`. Every run exited 0 and explicitly
  reported `Failed: 0, Passed: 24, Skipped: 0, Total: 24`: 10 of 10 runs, 240 test executions.
- A temporary reviewer control restored the old ending and ran 400 trials in 40-way batches. It
  produced `397 delete-completed` and `3 UnauthorizedAccessException: Access to the path
  'screen.jpg' is denied.` The control required at least one access-denied result, collected exactly
  one control test, and exited 0. The temporary source was then removed.
- After removing that control, the solution was rebuilt and the final x64 DLL again explicitly ran
  24 `PreviewTapTests`, all passing.
- The implementation head's GitHub checks were all green when first reviewed: Windows, Linux, macOS,
  and evidence-identity on both the push and pull-request runs. After the review commit advanced the
  PR head, both new Linux checks failed as recorded in the blocking finding above. The current head,
  not the earlier green commit, controls the merge gate.

The first attempt to run the temporary control built the test project without the solution's x64
platform and therefore updated `bin/Release` rather than the required x64 DLL. VSTest then collected
zero matching tests while exiting 0. That empty run was rejected, not counted; the solution was
rebuilt and the successful control above was collected from the x64 DLL.

## Scope

Read:

- issue #251 in full, including its comments (there are none);
- PR #253 metadata, body, commit, current checks, and the full nine-file diff;
- every file under `docs/cencon/proof/flaky-251/`, treating it as claims rather than authority;
- the complete `PreviewTap`, `PreviewChores`, and `PreviewTapTests` implementations, the pre-change
  affected test, all `PreviewTap` references, and the other stalled-release sites;
- the exact failed Actions job for the issue's cited commit, plus the two older committed traces
  cited by the proof;
- the repository instructions and `docs/cencon/DEVELOPMENT_METHOD.md`.

Ran:

- the required Release solution build;
- ten fail-closed runs of the affected class from the required x64 DLL;
- an independent known-bad teardown control, followed by removal of its source, a clean rebuild, and
  one final affected-class run.

Could not reach:

- I did not run the entire Windows suite independently; the PR's full-suite logs and GitHub CI cover
  that broader surface, but they are not this review session's run.
- I did not independently run Linux or macOS, and did not reproduce a genuinely unresponsive
  filesystem, reparse point, or filter driver. The production disposal behavior was judged from the
  unchanged code path and the existing bounded-stop tests.
- I did not launch the application, bind to port 7882, or connect to port 7882. This change has no
  running-app behavior to exercise.
