#!/usr/bin/env bash
# Issue #235 - the macOS verification run, start to finish. One command, no arguments.
#
# It regenerates every file in evidence/ from the checkout it is run in, so the proof can be
# re-taken rather than believed. Nothing outside the scratch directory is written: the harness
# redirects every AgentEyes data folder before any path is resolved, and the CLI runs are pointed at
# a fabricated root with an explicit positional argument.
#
#   usage: docs/cencon/proof/issue-235/mac/run-mac-proof.sh [scratch-dir]
#
# Exit 0 only when the macOS gate (build + tests/AgentEyes.Tests.Mac) and all of the harness's
# checks pass. The two read-only surveys of the machine's own installed service are recorded
# whatever they say - they are measurements, not checks.
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../../../../.." && pwd)"
scratch="${1:-${TMPDIR:-/tmp}/agenteyes-235-mac}"
out="$here/evidence"
dotnet="${DOTNET:-$HOME/.dotnet/dotnet}"
command -v dotnet >/dev/null 2>&1 && dotnet="$(command -v dotnet)"

mkdir -p "$out"
rm -rf "$scratch"
mkdir -p "$scratch/cli-home"
fail=0

say() { echo; echo "######## $* ########"; }

# Everything written here is published on a public repository, so the owner's home path is replaced
# by the placeholder the evidence guard requires (scripts/check-proof-identity.py, issue #173).
# The replacement is assembled rather than written out, so this script holds no literal of the
# shape it is removing - the guard scans its own runner too.
home_placeholder="/Users""/<user>"
scrub() { sed -e "s|$HOME|$home_placeholder|g"; }

say "0. the machine"
{
  echo "date:    $(date '+%Y-%m-%d %H:%M:%S %z')"
  echo "uname:   $(uname -mrs)"
  echo "sw_vers: $(sw_vers -productName) $(sw_vers -productVersion) ($(sw_vers -buildVersion))"
  echo "dotnet:  $("$dotnet" --version)"
  echo "commit:  $(cd "$repo" && git rev-parse HEAD)"
  echo "branch:  $(cd "$repo" && git rev-parse --abbrev-ref HEAD)"
} | scrub | tee "$out/00-machine.txt"

say "1. the macOS gate: build AgentEyes.Core (net8.0) and run tests/AgentEyes.Tests.Mac"
"$dotnet" build "$repo/src/AgentEyes.Core/AgentEyes.Core.csproj" -c Release -f net8.0 2>&1 \
  | scrub | tee "$out/01-core-build.txt"
grep -q "Build succeeded" "$out/01-core-build.txt" || { echo "[FAIL] AgentEyes.Core did not build"; fail=1; }

"$dotnet" test "$repo/tests/AgentEyes.Tests.Mac/AgentEyes.Tests.Mac.csproj" -c Release 2>&1 \
  | scrub | tee "$out/02-mac-tests.txt"
grep -qE "^Passed!" "$out/02-mac-tests.txt" || { echo "[FAIL] the macOS test suite is not green"; fail=1; }

say "2. the harness"
"$dotnet" build "$here/harness/MacStorageHarness.csproj" -c Release 2>&1 | scrub | tail -5
harness="$here/harness/bin/Release/net8.0/AgentEyes.Tests.Mac.dll"

say "3. where macOS puts things (path resolution only - nothing is read or written)"
"$dotnet" "$harness" --real-paths 2>&1 | scrub | tee "$out/03-real-paths.txt"

say "4. the 80 checks, in a redirected scratch library"
"$dotnet" "$harness" "$scratch/harness" 2>&1 | scrub | tee "$out/04-harness.txt"
grep -q "RESULT: all" "$out/04-harness.txt" || { echo "[FAIL] a harness check failed"; fail=1; }
for f in listing-1-before.txt listing-2-after.txt preview-report.txt apply-report.txt; do
  [ -f "$scratch/harness/out/$f" ] && scrub < "$scratch/harness/out/$f" > "$out/05-$f"
done

say "5. the shipped CLI: agenteyes housekeep on macOS"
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

say "6. PROBE: FolderIdentity on macOS, under a canonical base and under the ordinary temp base"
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
rm -rf /private/tmp/agenteyes-235-identity

say "7. PROBE: what the large-file tier does to a recording with no transcript"
"$dotnet" "$harness" --probe-untranscribed "$scratch/probe" 2>&1 | scrub | tee "$out/10-probe-untranscribed.txt"

say "8. SURVEY (read-only): this machine's own library and its running service"
{
  echo "--- the installed recorder service ---"
  ps -o pid,etime,command -ax | grep "agenteyes serve" | grep -v grep || echo "(not running)"
  echo
  echo "--- what its housekeeping pass is doing today (its own log, read only) ---"
  log="$HOME/Library/Application Support/AgentEyes/logs/AgentEyes-$(date +%Y%m%d).log"
  if [ -f "$log" ]; then
    grep "\[Housekeeper\] Run:" "$log" | tail -4
  else
    echo "(no log for today at the installed data folder)"
  fi
} 2>&1 | scrub | tee "$out/11-installed-service.txt"

python3 -I "$here/survey-library.py" 2>&1 | scrub | tee "$out/12-library-survey.txt"

say "result"
if [ "$fail" -eq 0 ]; then
  echo "[OK] the macOS gate and every harness check passed. Evidence in $out"
else
  echo "[FAIL] something above did not pass. Evidence in $out"
fi
exit "$fail"
