# Review Gate - PR #255 (issue #174): test ports never collide, and no test touches 7882

Reviewed by a separate review session (method D7) on 2026-11-28/29, head commit 385e954, in a
worktree of its own. I read code I did not write; I changed none of it.

**Verdict: PASS. No blocking findings.** The named cause is real, it is the cause of the observed CI
failure, the fix removes the second bind at its root, and the production change cannot strand the
Control API. Two non-blocking notes below, one of them a survivor of the same bug shape outside this
issue's scope.

## What I read

- Issue #174 with its three owner comments, the PR description, the full diff against origin/main
  (44 files, 1616 insertions, 53 deletions), and `docs/cencon/proof/flaky-174/README.md` with its
  evidence files. The proof was treated as testimony, not as evidence, until I had run the same
  shapes myself.
- The .NET 8 runtime source (dotnet/runtime, branch release/8.0): `HttpListener.cs`,
  `HttpListener.Managed.cs`, `HttpListenerPrefixCollection.cs`, `HttpEndPointManager.cs`,
  `HttpEndPointListener.cs`. This is where the cause has to be checked, because the PR's claim is
  about what the runtime does inside `Close()`.
- `HeadlessControlServer.cs` (constructor, `Start`, the accept loop, `Dispose`) and its one caller,
  `HeadlessHost.Run`. `RestServer.cs` (Windows) and `DevThrottleSignIn.cs`, the other two
  `HttpListener` users in `src/`, for the "does the same race survive elsewhere" question.
- `ci.yml`, the four test project files, `TestPorts.cs`, `ProductPortGuard.cs`,
  `ProductPortGuardTests.cs`, `ProductPortIsolatedNetworkTests.cs`,
  `HeadlessControlServerDisposeTests.cs`, and the four edited test files.

## Is the cause real, and is it the cause of the CI failure? Yes, from the runtime source

Managed `HttpListener` (Linux and macOS):

- `Stop()` calls `Close(false)`, which calls `HttpEndPointManager.RemoveListener(this)`. That walks
  `listener.Prefixes`, finds the endpoint listener in the static table, removes the prefix, and when
  the endpoint has no prefixes left it closes the socket and drops the table entry. The prefix stays
  in `listener.Prefixes`. State becomes Stopped.
- `Close()` then calls `Dispose()` -> `Close(true)` -> `RemoveListener(this)` again. For each prefix
  still in `listener.Prefixes` it calls `RemovePrefixInternal`, which calls `GetEPListener`. When
  the table has no entry for that address and port, `GetEPListener` constructs a NEW
  `HttpEndPointListener`, and that constructor binds the socket. So the old Dispose bound the port a
  second time after releasing it, and `GetEPListener` turns the `SocketException` into
  `HttpListenerException` "Address already in use" when something else holds the port by then.

That is the frame-for-frame stack in the CI log (`GetEPListener <- RemovePrefixInternal <-
RemoveListener <- Close(Boolean) <- Dispose <- Close <- HeadlessControlServer.Dispose`), and it is
the stack in the owner's fourth comment (run 46220424354, PR #252, a change that never touched the
server). The issue's flagged assumption, a leftover listener from an earlier test, was wrong, and
the PR says so. Windows `HttpListener` is http.sys and has none of this path, which is why only the
Linux job flaked.

## Does the fix remove the race at its root? Yes

New Dispose: no `Stop()`. On a listener that started, `Prefixes.Clear()` -> `RemoveAll(true)` ->
state is Started -> `RemovePrefixCore` -> `RemovePrefixInternal` -> `GetEPListener` FINDS the live
table entry (nothing was removed yet), removes the prefix, closes the socket through
`CheckIfRemove` / `RemoveEndPoint`, then clears the prefix list. `Close()` then walks an empty
prefix list and binds nothing; `Cleanup(true)` aborts the pending `GetContext`. On a listener that
never started, `RemoveAll` skips the endpoint work (state is not Started) and clears the list; same
empty walk in `Close()`. After a failed `Start()`, the runtime has already set the state to Closed
inside `Start`'s catch, so `Prefixes` would throw `ObjectDisposedException` (the PR's case G) and
`Close()` is a no-op; the PR skips `Clear()` there with `_startFailed`. There is no path left on
which Dispose binds.

Could the same race survive elsewhere? Not for this server. The other managed-listener user is
`DevThrottleSignIn.SignInAsync` (non-blocking note 1 below). `RestServer` is Windows-only (http.sys).

## Is the production change safe for an always-on recorder? Yes

- `Dispose` is reached in the product only through `using var server` in `HeadlessHost.Run`: at
  process exit after `Shutdown` has kept any running recording, or on the way out after a failed
  `Start()`. No code path disposes the server and keeps serving, so nothing can be stranded.
- The accept loop catches `HttpListenerException`, `ObjectDisposedException` and
  `InvalidOperationException` from `GetContext` and returns when `_running` is false, which Dispose
  sets first. The Close-without-Stop ordering changes which of those three the loop sees, and all
  three are caught.
- The failed-Start path improves: `agenteyes serve` against a held port now reports the
  `UsageException` with the fix instead of the raw "Address already in use" that the old Dispose
  threw out of the `using` block and that replaced it. My old-control run below shows exactly that
  replacement on the old code.
- Port and routes unchanged; the diff to `HeadlessControlServer.cs` is the Dispose body, a flag set
  in `Start`'s catch, and two fields.

## Can the tripwire fire falsely, or touch 7882 itself? No

- It fires only on a `System.Net.Sockets` `ConnectStart` event whose payload names an
  `InterNetwork`/`InterNetworkV6` address whose first two sockaddr bytes read 7882, and only when
  `/proc/self/net/dev` lists more than `lo`. Other address families return null. The parse is
  tested against the exact strings the runtime emits (five positive, five negative cases). A bind
  never raises `ConnectStart`, and the probe in `TestPorts` is a bind, so the allocator cannot trip
  it. A port the OS hands out that equals 7882 is refused by `TestPorts` before anything binds it.
- The guard never connects or binds; it reads an event payload string. The only code that connects
  to 7882 is the one `[IsolatedNetworkFact]`, which is reported Skipped unless the process's own
  namespace has `lo` alone, and CI's new step fails unless that test RAN (Skipped must be 0).
- The cost of a true fire is the whole test host (`Environment.FailFast`), reported as "Test host
  process crashed" with the guard's message and the connecting stack. That is the intended shape:
  a connect to a live recorder is not a result to read afterwards.
- A connect to a REMOTE host on port 7882 would also fire. No test does that, and the rule is
  "no test touches 7882", so I judge that correct rather than false.

Not a Skip, retry, timeout or serialisation: no `[Collection]` was added, no timeout changed, and
the one `Skip` is the explicit isolated-namespace skip the owner's third comment asked for, paired
with a CI step that fails if the test did not run.

## What I ran

Windows, this laptop, with the owner's live recorder LISTENING on 127.0.0.1:7882 for the whole
session (PID 4, http.sys), so the tripwire was armed against a real target the entire time:

| Run | Result |
|---|---|
| `dotnet build AgentEyes.sln -c Release` | Build succeeded, 0 warnings, 0 errors |
| x64 `AgentEyes.Tests.dll`, filter `HeadlessControlServerDisposeTests`, `ProductPortGuardTests`, `AlwaysOnAppTests`, `AlwaysOnHistoryTests`; 12 sequential runs | 12/12 passed, 133 tests each, 0 skipped; 7882 still held by the recorder afterwards |

Linux, Docker `mcr.microsoft.com/dotnet/sdk:8.0` on this machine, from a `git archive` of head
385e954 in the scratchpad (never the worktree), DLL `tests/AgentEyes.Tests.Linux/bin/Release/net8.0/
AgentEyes.Tests.Linux.dll`, filter `HeadlessControlServerFramingTests|HeadlessControlServerDisposeTests|
ProductPortGuardTests|ProductPortIsolatedNetworkTests` (59 tests):

| Run | Result |
|---|---|
| NEW, `--network none`, 12 sequential runs | 12/12 passed, 59 tests each, Skipped 0 (the canary ran in the container's own namespace) |
| NEW, `--network none`, 4 containers at once x 3 rounds | 12/12 passed (separate namespaces: weaker than it looks, so also:) |
| NEW, ONE `--network none` container, 4 test processes at once x 3 rounds | 12/12 passed, no tripwire |
| OLD-CONTROL (same tree with `HeadlessControlServer.cs` reverted to origin/main), `HeadlessControlServerDisposeTests` | **2 of 3 FAIL**: `Dispose_NeverStartedOnAPortSomebodyHolds` throws `HttpListenerException (98): Address already in use`, and `Start_PortSomebodyHolds` gets `HttpListenerException` where `UsageException` was expected. The exact CI exception, reproduced on demand |
| OLD-CONTROL, `HeadlessControlServerFramingTests`, 10 sequential runs | 10/10 passed - as expected: without a stranger in the microsecond window the old code does not fail, which is why it was a flake and why the Dispose tests hold the port deliberately |
| NEW, networked container (`lo eth0`), `ProductPortIsolatedNetworkTests` | Skipped 1, Passed 0, no tripwire: the skip reports itself |
| NEW + the proof's planted `HttpClient.GetAsync("http://127.0.0.1:7882/status")` test, networked container (`lo eth0`, 7882 is the container's own loopback, no route to the host) | `The active test run was aborted ... [ProductPortGuard] A test tried to CONNECT to port 7882 ... Address: InterNetworkV6:28:{30,202,...}`, `dotnet test` exit 1 |

Nothing I ran bound or connected to 7882 on this machine. The only connects to 7882 happened inside
Docker network namespaces that have no route to the host's loopback.

CI on head 385e954: evidence-identity, windows, linux (including the new `unshare --net` step) and
macos all green, two complete runs (46223409474, 46223413743).

## Non-blocking notes

1. **The same Stop-then-Close shape survives in `DevThrottleSignIn.SignInAsync`** (`src/AgentEyes.Core/
   DevThrottle/DevThrottleSignIn.cs`): `listener.Stop()` after the browser callback, then the `using`
   disposes it at method exit. On Linux and macOS (`agenteyes signin`, the desktop app's Settings
   sign-in) that `Close()` re-binds the ephemeral redirect port and can throw "Address already in
   use" AFTER `DevThrottleAccount.Save(cred)` has run, turning a sign-in that succeeded into a reported
   failure. Same window size as the fixed one, same mechanism. Out of #174's stated scope (tests and
   the Control API server), so it is not this PR's defect; it needs its own issue. Not fixed here.
2. **The allocator's cross-process window is real and stated honestly** in `TestPorts.cs` and the
   proof: another process's own port-0 bind could take the port between the probe's release and the
   server's bind. The lock closes every in-process window, which is the one that was observed
   (#161 pass 2). `HttpListener` cannot bind port 0, so closing the last window would mean another
   server implementation; correctly left out of scope. One nit for a later pass: the source rule
   exempts `RuleFiles` by bare file name, so a future `TestPorts.cs` anywhere under `tests/` would be
   exempt too.
3. The branch is one commit on 1043af7 and origin/main has moved on by #250/#252 (the Housekeeper
   delete seam); GitHub reports MERGEABLE with no conflict and the two changes share no file. CI ran
   on the head, not on the merge result; the areas are disjoint.

## What I could not reach

- macOS: the Mac suite compiles the Dispose tests and the guard and ran green on CI; I did not run it
  locally.
- The proof's canary count ("0 connections accepted"): my planted-test run proves the run is aborted
  before the connect, which is the stronger half; I did not stand up a listener to count.
- A real cross-process port collision in the allocator window; neither did the author. It was not
  observed in 12 runs of four processes sharing one namespace.
