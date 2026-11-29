# Issue #174 - test ports never collide, and no test touches 7882

Branch `flaky-174-test-ports`, cut from `origin/main` 1043af7. Owner ruling 2026-11-29: no flaky tests - fix
the root cause or delete the test. Nothing here is skipped, retried, given a longer timeout, or serialised to
hide a race.

## The cause, with evidence (acceptance criterion 1)

**The bind:** `HeadlessControlServer.Dispose()` - product code, not the test - called `HttpListener.Stop()`
then `HttpListener.Close()`. On Linux and macOS, HttpListener is the managed implementation, and its
`Close()` re-binds the port for every prefix it cannot find in its live endpoint table. `Stop()` had
just taken the prefix out of that table. So every Dispose released the port and then **bound it a
second time**.

**The port:** the test's own ephemeral port P. It was released by `Stop()` microseconds earlier, so it
was free for the OS to hand to anyone.

**What held it:** whatever was handed P in the window between `Stop()` and `Close()`. When anything was,
`Close()` threw. The CI log records the throw, not the holder (see "What is not proved").

The CI failure is this shape exactly - `evidence/ci-43912705840-linux-attempt1.txt`, the excerpt of job
133458583635, frame for frame:

```
System.Net.HttpListenerException : Address already in use
   at System.Net.HttpEndPointManager.GetEPListener(...)
   at System.Net.HttpEndPointManager.RemovePrefixInternal(...)
   at System.Net.HttpEndPointManager.RemoveListener(...)
   at System.Net.HttpListener.Close(Boolean force)
   at System.Net.HttpListener.Dispose()
   at System.Net.HttpListener.Close()
   at AgentEyes.Headless.HeadlessControlServer.Dispose() ... HeadlessControlServer.cs:line 535
   at AgentEyes.Tests.Linux.HeadlessControlServerFramingTests.Dispose() ...
```

The issue's flagged assumption - "a leftover listener from an earlier test" - was wrong. **The listener
that collided was the server's own Dispose re-binding its port.** It did not happen at bind time and was
not caused by a listener someone forgot to dispose.

The same mechanism is a **product bug** too. `agenteyes serve` does `using var server = ...;
server.Start();`. When another AgentEyes holds the port, `Start()` throws its clear UsageException. The
old Dispose's `Stop()` then threw ObjectDisposedException (which was swallowed), but left the listener
able to re-bind, and the `Close()` after it hit the held port. The raw `Address already in use` replaced
the explanation.

`experiment/Program.cs` measures every lifecycle shape on this runtime. Output is in
`evidence/experiment-linux.txt` (Docker `--network none`, .NET 8.0.34) and
`evidence/experiment-windows.txt` (.NET 8.0.31):

| Case | Linux (managed HttpListener) | Windows (http.sys) |
|---|---|---|
| A: OLD - started; `Stop()`; stranger binds P; `Close()` | THREW Address already in use (the CI stack) | OK |
| B: OLD - never started; stranger holds P; `Stop()`; `Close()` | THREW Address already in use | OK |
| C2: OLD - `Start()` fails; `Stop()` (ObjectDisposedException swallowed); `Close()` | THREW Address already in use | OK |
| D: NEW - started; served; `Prefixes.Clear()`; stranger binds P; `Close()` | OK | OK |
| E: NEW - never started; stranger holds P; `Prefixes.Clear()`; `Close()` | OK | OK |
| F: NEW - `Start()` fails; `Close()` alone | OK | OK |
| G: after a failed `Start()`, touching `Prefixes` | ObjectDisposedException | ObjectDisposedException |

Windows never re-binds, which is why the flake was Linux-only (macOS uses the same managed listener).
Case G is why the fix does not clear the prefixes after a failed Start: the runtime has already closed
the listener there.

## The fix

1. **`src/AgentEyes.Core/Headless/HeadlessControlServer.cs`** - `Dispose()` no longer calls `Stop()`. It
   clears the prefixes, which removes a live one through the normal path and binds nothing, then calls
   `Close()` once. After a failed `Start()` it calls `Close()` alone. It is idempotent. The Control API
   port and every request path are unchanged.
2. **`tests/Shared/TestPorts.cs`** - the one allocator, linked into every suite. HttpListener cannot be
   asked for port 0, so the port comes from the OS: bind 127.0.0.1:0, read back the assigned port,
   release it, then start the server on it. The probe and the start run **under one process-wide lock**,
   so two test classes in one process can never be handed the same port. Every test that binds goes
   through it: the framing tests and the four Windows RestServer tests, which each had their own copy
   of the probe with no lock. A port from it is checked to be not 7882. `HoldAFreePort()` gives a
   collision control its "stranger".
3. **The guard, `tests/Shared/ProductPortGuard.cs` + `ProductPortGuardTests.cs`**, linked into all four
   suites (Windows, DesktopApp, Linux, Mac):
   - **Runtime tripwire.** A module initializer subscribes to the runtime's `System.Net.Sockets`
     telemetry. That reports every connect on the connecting thread, **before** it is attempted. A
     connect to port 7882 outside an isolated network namespace ends the run with `Environment.FailFast`,
     naming the address and stack. The connect never leaves the process.
   - **Source rule** (`NoTestSourceBindsOrNamesTheProductPort`). It covers binds, which no telemetry
     reports, including Windows http.sys. Any test line fails if it names 7882, `DefaultPort`,
     `LocalAppConfig.Base/Port`, `ControlClient.BaseUrl` or `ProductPort`. So does any raw bind API
     (`new TcpListener/HttpListener/UdpClient/Socket`, `Prefixes.Add`, `.Bind(`), and any
     RestServer/HeadlessControlServer constructed without TestPorts. Comments are ignored; strings are
     not. Five data-only lines (config JSON, link text) are excused by name with a reason, and an excuse
     that stops matching fails the rule.
   - **Isolated namespace.** A test that genuinely needs 7882 lives in a `*IsolatedNetworkTests.cs` file
     as an `[IsolatedNetworkFact]`. It runs only where `/proc/self/net/dev` lists `lo` alone, and is
     reported SKIPPED with the reason everywhere else. A plain `[Fact]` in such a file fails the rule.
     CI's new Linux step runs these tests under `sudo unshare --net` and **fails unless they ran**
     (Skipped must be 0).
4. **The collection marker** (`LoopbackServerCollection`, from #161 pass 2) is **not on main**. It exists
   only on #161's open PR #175, together with `LibraryRedirectTests.cs` and its 7882 bind
   (`DefaultPortFreeFactAttribute`). See "#175" below.

## Port audit (acceptance criterion 4)

Every test that binds or connects, on main 1043af7. Method: `grep -rnE` over `tests/**/*.cs` (bin, obj
and the evidence corpus excluded) for `HttpListener|TcpListener|Socket|UdpClient|TcpClient|HttpClient|
.Bind(|.Connect(|ConnectAsync|Prefixes.Add|127.0.0.1|localhost|7882|DefaultPort|LocalAppConfig.(Base|Port)|
ControlClient.BaseUrl`, each hit read by hand.

| Test | Suite | Binds / connects | Strategy before | After |
|---|---|---|---|---|
| `HeadlessControlServerFramingTests` (20 cases) | Linux | binds HeadlessControlServer (managed HttpListener); raw TcpClient connects to it | private `FreePort()` probe-release, no lock; **Dispose re-bound the port** | `TestPorts.StartOnFreePort`; Dispose fixed |
| `AlwaysOnAppTests.GetAlwaysOn_ReturnsTheSavedKeepSettingsInSeconds` | Windows | binds RestServer (http.sys); HttpClient to it | private `FreePort()` probe-release, no lock | `TestPorts.StartOnFreePort` |
| `AlwaysOnHistoryTests` `GetAlwaysOnHistory_ReturnsTheEventsAsJsonNewestFirst_FilteredByKindAndSince`, `GetAlwaysOnHistory_BadKindOrSince_Is400WithTheReason`, `GetAlwaysOn_ReportsTheSilentMicBannerAndTheMicState` | Windows | binds RestServer; HttpClient to it | private `FreePort()` probe-release, no lock | `TestPorts.StartOnFreePort` |
| `DesktopAppPlatformTests` socket tests | Linux | Unix domain sockets (SingleInstance) | per-test directory from `LinuxTestIsolation.NewSocketDir` | unchanged - no TCP port |
| `FfmpegChildRegistryTests`, `CaptureWatchdogWiringTests`, `CaptureWriterReapTests` | all | start `ping 127.0.0.1` as a stand-in child process | ICMP, no port | unchanged |
| `PublishedPluginAssetTests` | Windows | HttpClient to `https://github.com` | outbound 443 | unchanged |
| `UpdateChannelTests` | Windows | HttpClient over an in-memory `StubChannel` | no socket | unchanged |
| NEW `HeadlessControlServerDisposeTests` | Windows, Linux, Mac | holds a stranger port; starts a server | `TestPorts.HoldAFreePort` / `StartOnFreePort` | - |
| NEW `ProductPortGuardTests` | all four | listeners and connects on OS-assigned ports | `TestPorts` | - |
| NEW `ProductPortIsolatedNetworkTests` | Linux (isolated step) | **connects** to 7882, binds nothing | isolated namespace only | - |

**No test on main binds 7882 (criterion 3).** Method:

- the grep above;
- the source rule, which runs on every suite and is green;
- the runtime tripwire, which would have ended both full Windows runs below at the first connect to
  7882, and did not.

The only mentions of 7882 in test code are the five data-only lines the rule excuses by name.

## Positive controls (acceptance criterion 2)

**Deliberate collision.** `HeadlessControlServerDisposeTests` holds the port the server wants for the
whole test, so the collision is certain rather than hoped for. Both trees were built from identical
sources; OLD-CONTROL differs only in that `HeadlessControlServer.cs` is reverted to main. Linux
container, `--network none`:

| Tree | Result | File |
|---|---|---|
| OLD-CONTROL | **2 of 3 FAIL** every time: `HttpListenerException (98): Address already in use` from `GetEPListener <- RemovePrefixInternal <- HeadlessControlServer.Dispose`, and the failed-start case reporting HttpListenerException instead of UsageException | `evidence/control-old.txt` |
| NEW | 3 of 3 pass | `evidence/control-new.txt` |

On Windows these three tests pass on both trees (http.sys binds nothing in Close, per the table above).
There they hold the contract and cannot fail the old code.

**Tripwire, outside an isolated namespace.** This runs in a networked container (interfaces `lo eth0`).
A canary listens on 127.0.0.1:7882 inside the container's own namespace, never the host's. A planted
test (never committed) does `HttpClient.GetAsync("http://127.0.0.1:7882/status")`, the shape #161 pass 4
found. Result, in `evidence/tripwire-control.txt`: `The active test run was aborted ... [ProductPortGuard]
A test tried to CONNECT to port 7882 ...`, with the connecting stack, and **canary connections
accepted: 0**.

**Tripwire, inside an isolated namespace (the canary test).** `ProductPortIsolatedNetworkTests` connects
to 7882 for real and asserts the tripwire counted it. It ran and passed in `--network none` and in the
dry run of CI's `unshare --net` step (`evidence/ci-isolated-step-dryrun.txt`). It was reported SKIPPED
in the networked run.

**A flake this change introduced and then removed.** The first version of that canary *bound* 7882 as a
stand-in listener. With four suites running at once it failed in 28 of 40 runs (`SocketException:
Address already in use`): a fixed-port test colliding with copies of itself, which is the bug class this
issue is about. That first version was kept out of the repository and rerun for this record, in
`evidence/stress-linux-fixedcanary.txt`. The committed canary binds nothing, because telemetry reports
the connect attempt: 40 of 40 (`evidence/stress-linux-new.txt`).

**The source rule's own controls.** It must find each of 12 planted shapes and must not flag 6 clean
ones. These are `Findings_PlantedShape_IsFound`, `Findings_CleanShape_IsNotFound` and the isolated-file
pair. The rule also asserts it scanned more than 100 files, so an empty scan cannot pass.

## Gates (criterion 5)

| Run | Result |
|---|---|
| `dotnet build AgentEyes.sln -c Release` | Build succeeded, 0 errors |
| `dotnet test AgentEyes.sln -c Release` (Windows laptop) | AgentEyes.Tests 2765 passed, 16 skipped, of 2781; DesktopApp 58 of 58 |
| same with `AGENTEYES_FFMPEG_TESTS=1`, run 1 | **1 FAILED**: `PublishedPluginAssetTests.PublishedScripts_MatchRepoSource_AndCarryNoStaleCredentialPath`, IOException "being used by another process" reading `plugins/qa-walk-companion/plugin.json` - not a port, not touched here; reported to the lead as its own flake (see below) |
| same with `AGENTEYES_FFMPEG_TESTS=1`, run 2 | AgentEyes.Tests 2784 passed, 1 skipped, of 2785; DesktopApp 58 of 58 |
| Linux suite, container, non-root, networked | 579 passed, 4 failed, 4 skipped, of 587 |
| Linux suite, container, non-root, `--network none` | 580 passed, 4 failed, 3 skipped, of 587 (the canary runs) |
| Linux suite on **untouched main**, same container | 541 passed, 4 failed, 3 skipped, of 548 - **the same 4 failures** |
| Mac test project | compiles (container); runs on CI |
| Loop, Linux: framing + dispose + guard + isolated classes, 50 sequential runs | **50/50** (`evidence/loop-linux-new-50.txt`) |
| Loop, Linux: the same, 4 processes at once x 10 | **40/40** NEW, 0/40 OLD-CONTROL (`evidence/stress-linux-*.txt`) |
| Loop, Windows: guard + dispose + AlwaysOnApp + AlwaysOnHistory, 30 sequential runs | **30/30** (`evidence/loop-windows-30.txt`) |

The 4 container failures (`CaptureOwnershipTests.TryAcquire_HolderProcessKilled_ClaimIsFreedByTheOs` and
three `ProcessIdentityTests`) are pre-existing artefacts of the container: PID 1 and process ownership
there are not a desktop's. They fail identically on untouched main and are untouched by this change. CI
runs the suite on a real runner, and the CI runs are listed in the pull request.

**Parallel, not serialised.** No test class touched here carries a `[Collection]`. xunit runs classes in
parallel by default, and the stress runs four suites at once on top of that.

## What is not proved
- **A separate flake seen once, NOT fixed here.** The first opt-in Windows run failed
  `PublishedPluginAssetTests.PublishedScripts_MatchRepoSource_AndCarryNoStaleCredentialPath` with a
  sharing violation on `plugins/qa-walk-companion/plugin.json` (`evidence/windows-gate-ffmpeg-summary.txt`).
  `PluginRegistryChannelTests` copies that same file at line 306 and runs in parallel. That is a file
  race, not a port race, so it is outside #174 and was reported to the lead as its own issue rather than
  fixed or retried away. Run 2 was green.

- **The CI holder's identity.** The failed CI log shows the throw, not who was handed P in that
  microsecond window. That is not needed: the fix removes the second bind, so there is no window left
  to lose.
- **A cross-process race in the allocator.** Another process's own port-0 bind could be handed P in the
  microseconds between the probe's release and the server's bind. The lock covers every test in the
  process; it cannot cover a different process. That needs a foreign bind inside the window AND the
  same random pick from roughly 14,000 (Linux) or 16,000 (macOS, Windows) candidates. It has not been
  observed, including in the four-process stress runs above. HttpListener cannot bind port 0, so the
  only way to close it completely would be a different server implementation in the product. That is
  out of this issue's scope.
- **Binds and child processes are invisible to the tripwire.** The source rule covers binds, but only
  what test source names: a port computed at run time and then bound is not seen.
- **macOS was not run locally.** It runs on CI.

## #175 (issue #161) - what it needs when it rebases

On rebase, the source rule here will fail #175 until it complies. That is deliberate.

- Delete `LoopbackServerCollection` and the `[Collection(...)]` on `HeadlessControlServerFramingTests`
  and `LibraryRedirectTests`. Start every loopback server with `TestPorts.StartOnFreePort`.
- Move the test that plays the service on the default port (`DefaultPortFreeFactAttribute`) into a
  `*IsolatedNetworkTests.cs` file as an `[IsolatedNetworkFact]`. Today it binds 7882 wherever 7882 is
  free and answers every request with 200. CI's isolated step will then run it, so it still runs
  somewhere.
