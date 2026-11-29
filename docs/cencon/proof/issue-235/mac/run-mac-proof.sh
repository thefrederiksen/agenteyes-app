#!/usr/bin/env bash
# Issue #235 - the macOS verification run, start to finish. One command, no arguments.
#
# It regenerates EVERY file in evidence/ from the checkout it is run in, so the proof can be
# re-taken rather than believed: the directory is emptied first, so a file left by an older run
# cannot be carried forward as though this run had produced it.
#
#   usage: docs/cencon/proof/issue-235/mac/run-mac-proof.sh [scratch-dir]
#
# Nothing outside the scratch directory is written. Three things keep that true, and the first is
# the one the Review Gate's finding on PR #242 was about:
#
#   * This script never deletes a path it was given. Every scratch directory is created and removed
#     by the harness's own delete guard (--prepare-scratch / --remove-scratch), which refuses a path
#     that is, holds or sits inside one of the user's real folders, and refuses to empty a directory
#     it did not stamp. The guard runs BEFORE the isolation redirect, because a redirect cannot
#     protect a path that was already deleted on the way to installing it. The guard's own refusals
#     are checks M14 in evidence/04.
#   * The harness redirects every AgentEyes data folder into the scratch directory before any path
#     is resolved.
#   * The CLI runs are pointed at a fabricated root with an explicit positional argument.
#
# The one disclosed side effect: a CLI run still appends ordinary log lines to the real
# ~/Library/Application Support/AgentEyes/logs, because overriding HOME does not move .NET's special
# folders on macOS. It writes no recording and no capture there. This is also why the service
# measurement below reads only trigger=repair-pass lines, and why it is taken BEFORE the CLI runs.
#
# Exit 0 only when the macOS gate (build + tests/AgentEyes.Tests.Mac), the expected number of
# harness checks, and the installed-service measurement all pass.
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../../../../.." && pwd)"
scratch="${1:-${TMPDIR:-/tmp}/agenteyes-235-mac}"
out="$here/evidence"
dotnet="${DOTNET:-$HOME/.dotnet/dotnet}"
command -v dotnet >/dev/null 2>&1 && dotnet="$(command -v dotnet)"

# The number of checks the harness is expected to run. It is written down HERE on purpose: the gate
# below demands this exact count, so a check that stops running - or a sweep that silently finds
# nothing to check - fails the run instead of reporting "all N pass" with a smaller N.
expected_checks=96

fail=0
say() { echo; echo "######## $* ########"; }

# Everything written here is published on a public repository, so the owner's home path is replaced
# by the placeholder the evidence guard requires (scripts/check-proof-identity.py, issue #173).
# The replacement is assembled rather than written out, so this script holds no literal of the
# shape it is removing - the guard scans its own runner too.
home_placeholder="/Users""/<user>"
scrub() { sed -e "s|$HOME|$home_placeholder|g"; }

# evidence/ is this script's own output directory inside the repository, and it is emptied so that
# every file in it comes from THIS run. It is the only directory this script removes, it is named by
# this script rather than by the caller, and git holds the previous contents.
case "$out" in
  */docs/cencon/proof/issue-235/mac/evidence) rm -rf "$out" ;;
  *) echo "[FAIL] refusing to empty an unexpected evidence directory: $out"; exit 1 ;;
esac
mkdir -p "$out"

say "0. the machine"
{
  echo "date:    $(date '+%Y-%m-%d %H:%M:%S %z')"
  echo "uname:   $(uname -mrs)"
  echo "sw_vers: $(sw_vers -productName) $(sw_vers -productVersion) ($(sw_vers -buildVersion))"
  echo "dotnet:  $("$dotnet" --version)"
  echo "commit:  $(cd "$repo" && git rev-parse HEAD)"
  echo "branch:  $(cd "$repo" && git rev-parse --abbrev-ref HEAD)"
  # The product code under test is main. The commit above is this proof branch, which carries only
  # documents - so it is the line below that says which build of the product was measured.
  echo "main:    $(cd "$repo" && git rev-parse origin/main 2>/dev/null || echo '(no origin/main)')"
  echo "tree:    $(cd "$repo" && git status --porcelain | wc -l | tr -d ' ') modified or untracked path(s) at the time of the run"
} | scrub | tee "$out/00-machine.txt"

say "1. MEASUREMENT (read-only): the service installed on this machine, taken BEFORE the CLI runs"
python3 -I "$here/survey-service.py" 2>&1 | scrub | tee "$out/11-installed-service.txt"
grep -q "\[OK\] the INSTALLED service" "$out/11-installed-service.txt" \
  || { echo "[FAIL] the installed service's own periodic pass is not evidenced by this run"; fail=1; }

python3 -I "$here/survey-library.py" 2>&1 | scrub | tee "$out/12-library-survey.txt"
# The survey promises to print no recording name and no exact figure. Assert the SHAPE of what it
# wrote rather than trusting it to keep that promise: a recording directory is a timestamp
# (YYYY-MM-DD_HHMMSS_mode - and no real one is written out here either), and an exact count of bytes
# is comma-grouped. Either one in this file
# would be new private operating history in a public repository.
if grep -nE '[0-9]{4}-[0-9]{2}-[0-9]{2}_[0-9]{6}|[0-9],[0-9]{3}' "$out/12-library-survey.txt"; then
  echo "[FAIL] the library survey printed a recording name or an exact figure (above)"; fail=1
fi

say "2. the macOS gate: build AgentEyes.Core (net8.0) and run tests/AgentEyes.Tests.Mac"
# --no-incremental on purpose: an up-to-date build prints "Build succeeded" without compiling a
# line, which is not evidence that this checkout compiles.
"$dotnet" build "$repo/src/AgentEyes.Core/AgentEyes.Core.csproj" -c Release -f net8.0 --no-incremental 2>&1 \
  | scrub | tee "$out/01-core-build.txt"
grep -q "Build succeeded" "$out/01-core-build.txt" || { echo "[FAIL] AgentEyes.Core did not build"; fail=1; }

"$dotnet" test "$repo/tests/AgentEyes.Tests.Mac/AgentEyes.Tests.Mac.csproj" -c Release 2>&1 \
  | scrub | tee "$out/02-mac-tests.txt"
grep -qE "^Passed!" "$out/02-mac-tests.txt" || { echo "[FAIL] the macOS test suite is not green"; fail=1; }

say "3. the harness, and the scratch directory its delete guard creates"
"$dotnet" build "$here/harness/MacStorageHarness.csproj" -c Release 2>&1 | scrub | tail -5
harness="$here/harness/bin/Release/net8.0/AgentEyes.Tests.Mac.dll"
"$dotnet" "$harness" --prepare-scratch "$scratch" || { echo "[FAIL] the delete guard refused the scratch path"; exit 1; }
mkdir -p "$scratch/cli-home"

say "4. where macOS puts things (path resolution only - nothing is read or written)"
"$dotnet" "$harness" --real-paths 2>&1 | scrub | tee "$out/03-real-paths.txt"

say "5. the $expected_checks checks, in a redirected scratch library"
"$dotnet" "$harness" "$scratch/harness" 2>&1 | scrub | tee "$out/04-harness.txt"
grep -qxF "[harness] RESULT: all $expected_checks check(s) PASS" "$out/04-harness.txt" \
  || { echo "[FAIL] the harness did not report exactly $expected_checks passing checks"; fail=1; }
for f in listing-1-before.txt listing-2-after.txt preview-report.txt apply-report.txt; do
  [ -f "$scratch/harness/out/$f" ] && scrub < "$scratch/harness/out/$f" > "$out/05-$f"
done

say "6. the shipped CLI: agenteyes housekeep on macOS"
cli="$repo/src/AgentEyes.Core/bin/Release/net8.0/agenteyes.dll"
"$dotnet" "$harness" --fabricate "$scratch/cli-root" 2>&1 | scrub
(cd "$scratch/cli-root" && find . -type f | sort) | scrub > "$out/06-cli-before.txt"
{
  echo "=== report only (no --apply), default ages ==="
  HOME="$scratch/cli-home" "$dotnet" "$cli" housekeep "$scratch/cli-root" 2>&1
  echo
  echo "=== refused: --days 7 --delete-days 5 --apply ==="
  HOME="$scratch/cli-home" "$dotnet" "$cli" housekeep "$scratch/cli-root" --days 7 --delete-days 5 --apply 2>&1
  echo "exit code: $?"
  echo
  echo "=== applied: --delete-days 365 --apply ==="
  HOME="$scratch/cli-home" "$dotnet" "$cli" housekeep "$scratch/cli-root" --delete-days 365 --apply 2>&1
  echo "exit code: $?"
} | scrub | tee "$out/07-cli.txt"
(cd "$scratch/cli-root" && find . -type f | sort) | scrub > "$out/08-cli-after.txt"
diff "$out/06-cli-before.txt" "$out/08-cli-after.txt" > "$out/09-cli-diff.txt"

say "7. PROBE: FolderIdentity on macOS, under a canonical base and under the ordinary temp base"
{
  echo "=== a canonical base: /private/tmp ==="
  "$dotnet" "$harness" --probe-identity "/private/tmp/agenteyes-235-identity" 2>&1
  echo
  echo "=== the ordinary macOS temp base: \$TMPDIR, which lives under the /var symlink ==="
  "$dotnet" "$harness" --probe-identity "$scratch/identity" 2>&1
  echo
  echo "=== the two symlinks every Mac has ==="
  ls -ld /var /tmp
} | scrub | tee "$out/06b-probe-folder-identity.txt"
"$dotnet" "$harness" --remove-scratch "/private/tmp/agenteyes-235-identity" | scrub

say "8. PROBE: what the large-file tier does to a recording with no transcript"
"$dotnet" "$harness" --probe-untranscribed "$scratch/probe" 2>&1 | scrub | tee "$out/10-probe-untranscribed.txt"
grep -q "\[OK\] PROBE RESULT" "$out/10-probe-untranscribed.txt" \
  || { echo "[FAIL] the 7-day tier took the keeper of a recording with no transcript (issue #243)"; fail=1; }

say "result"
if [ "$fail" -eq 0 ]; then
  echo "[OK] the macOS gate, all $expected_checks harness checks and the service measurement passed."
  echo "     Evidence in $out"
else
  echo "[FAIL] something above did not pass. Evidence in $out"
fi
exit "$fail"
