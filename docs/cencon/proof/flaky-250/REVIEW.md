PASS

# Independent review - PR #252

Reviewed head: `234a86bcf9846d0daeeb269dbc843b0e31de6415`

## Findings

No blocking findings.

## Judgment

The named cause is real. On the pre-fix code, `Housekeeper.BeforeDeleteRecordingValidates` was
process-wide mutable state. Each of the four re-validation tests installed a delegate that acted on
whatever directory reached the seam, while `HousekeepingTranscriptGuardTests` was free to run in
parallel. The two cited CI jobs both show the same 366-day guard test failing because its directory
still existed. The old code permits exactly that result: a concurrent Keep, pending-mux, capture-lock,
or work-claim delegate makes the final delete validation refuse the guard test's recording.

The fix removes the shared state instead of hiding the flake. The seam is now an argument owned by one
`Housekeeper.Run` invocation and is passed directly to that invocation's delete step. There is no
static storage left for another run to observe. The regression test forces the harmful interleaving:
pass A is parked inside its seam while the previously failing guard case completes as pass B, and it
positively asserts both that A's seam ran and that it never received B's directory. No test was
skipped, retried, serialized into a collection, or made conditional on an environment variable. The
60-second waits in the regression test are failure bounds around event-ordered synchronization; they
are not the mechanism that makes the test pass.

The production change is safe within the reviewed surface. `Housekeeper` is internal, and the two
production call sites in `Commands.cs` and `RepairService.cs` omit the optional argument, so they pass
null. The delete validation and rename-before-delete sequence is otherwise unchanged. This change
therefore neither reports a false success nor creates a path that can strand a recording. The same
race cannot survive through this seam: the old static name has no code reference, and the only
non-null callers are the scoped tests in `StorageSettingsTests`.

## Scope

Read:

- Issue #250, including its comment, and the two cited failed Windows CI job logs.
- The complete PR diff and commit at `234a86b`.
- `docs/cencon/proof/flaky-250/README.md` and `OldCodeControl.cs.txt`, treated as claims rather than as
  independent evidence.
- The full `Housekeeper` implementation, every `Housekeeper.Run` call site, both affected test
  classes, and the source/test references for the process-wide seam audit in the proof.

Ran on the reviewed head:

- `dotnet build AgentEyes.sln -c Release` - succeeded with 0 warnings and 0 errors.
- Listed the x64 DLL test inventory for `HousekeepingTranscriptGuardTests` and
  `StorageSettingsTests` - 136 discovered cases, including the new concurrency regression test.
- Ran those two classes from
  `tests/AgentEyes.Tests/bin/x64/Release/net8.0-windows10.0.19041.0/AgentEyes.Tests.dll` 10 times -
  every run passed 136/136 with 0 skipped and 0 failed (1,360 passing executions total).

Not reached:

- I did not rerun the archived old-code control, the full solution test suite, the opt-in ffmpeg
  tests, or the Linux and macOS suites. The old behavior was checked from the base source and the two
  actual failed CI logs; current cross-platform and full-suite coverage remains CI evidence.
- I did not launch the recorder or bind or connect to port 7882. This change has no running-app or
  control-server surface.
