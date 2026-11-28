#!/usr/bin/env python3
"""Issue #235 - a READ-ONLY measurement of the recorder service installed on THIS Mac.

What it is evidence for, and nothing else: that the INSTALLED service runs the housekeeping pass
itself, how often, and with which reportOnly flag. That matters because on macOS nothing sets
RepairService.HousekeepingSettings, so the pass runs on HousekeepingSettings' compiled defaults -
which issue #235 turned from report-only into real deletion.

Three deliberate restrictions, all from the Review Gate's findings on PR #242:

* Only log lines with trigger=repair-pass are read. The proof run's own CLI passes write
  trigger=cli lines to this same log (overriding HOME does not move .NET's special folders on
  macOS), and an earlier version of this evidence captured those and presented them as the
  service's. A tail of the log is not evidence about a particular caller; the trigger is.
* Only the pass START lines are printed. The 'done' lines carry recording counts and byte totals
  for the real library, which do not belong in a public proof corpus.
* It writes nothing, and reads no recording - only the service's own log and its deps.json.

Exit code 0 only when the evidence for the claim is actually present.
"""

import datetime
import json
import os
import re
import subprocess
import sys

DATA = os.path.expanduser("~/Library/Application Support/AgentEyes")
LOGS = os.path.join(DATA, "logs")
DEPS = os.path.join(DATA, "bin", "agenteyes.deps.json")
EXPECTED_MINUTES = 15.0          # RepairSchedule.Interval
START = re.compile(
    r"^(?P<time>\d\d:\d\d:\d\d\.\d\d\d) \[pid (?P<pid>\d+)\] \[INFO\] \[Housekeeper\] Run: "
    r"trigger=repair-pass, reportOnly=(?P<reportOnly>\w+), root=(?P<root>.*)$")


def running_service_pids() -> list:
    out = subprocess.run(["ps", "-o", "pid,etime,command", "-ax"],
                         capture_output=True, text=True, check=True).stdout
    rows = [r for r in out.splitlines() if "agenteyes serve" in r and "grep" not in r]
    for r in rows:
        print(f"  {r.strip()}")
    if not rows:
        print("  (no 'agenteyes serve' process is running)")
    return [int(r.split()[0]) for r in rows]


def installed_version() -> str:
    if not os.path.exists(DEPS):
        return "(no installed build at " + DEPS + ")"
    with open(DEPS, encoding="utf-8-sig") as f:
        libs = json.load(f).get("libraries", {})
    names = [k for k in libs if k.lower().startswith("agenteyes/")]
    return names[0].split("/", 1)[1] if names else "(not named in deps.json)"


def main() -> int:
    print("--- the installed recorder service, as a process ---")
    pids = running_service_pids()

    print()
    print("--- the version of the installed build, from its own deps.json ---")
    print(f"  agenteyes {installed_version()}")

    log = os.path.join(LOGS, f"AgentEyes-{datetime.date.today():%Y%m%d}.log")
    print()
    print("--- its housekeeping pass, from its own log: trigger=repair-pass lines ONLY, so this")
    print("    proof run's own CLI passes (trigger=cli) cannot be read as the service's ---")
    print(f"  log file: {log}")
    if not os.path.exists(log):
        print("  [FAIL] there is no log for today, so this run proves nothing about the service")
        return 1

    starts = []
    with open(log, encoding="utf-8", errors="replace") as f:
        for line in f:
            m = START.match(line.rstrip("\n"))
            if m:
                starts.append(m)

    print(f"  pass starts today: {len(starts)}")
    if len(starts) < 2:
        print("  [FAIL] fewer than two passes in today's log: the interval cannot be measured, so")
        print("         no claim about the service running this pass periodically is supported")
        return 1

    flags = sorted({m.group("reportOnly") for m in starts})
    roots = sorted({m.group("root") for m in starts})
    writers = sorted({int(m.group("pid")) for m in starts})
    print(f"  reportOnly on every one of them: {', '.join(flags)}")
    print(f"  root on every one of them      : {', '.join(roots)}")
    print(f"  written by pid(s)              : {', '.join(str(p) for p in writers)}")
    print(f"  the running service's pid(s)   : {', '.join(str(p) for p in pids) or '(none)'}")
    print()
    print("  first two and the last, verbatim (the 'done' lines are left out on purpose: they carry")
    print("  the real library's recording count and byte totals):")
    for m in [starts[0], starts[1], starts[-1]]:
        print(f"    {m.group(0)}")

    def at(m) -> datetime.timedelta:
        h, mi, rest = m.group("time").split(":")
        return datetime.timedelta(hours=int(h), minutes=int(mi), seconds=float(rest))

    gaps = [(at(b) - at(a)).total_seconds() / 60.0 for a, b in zip(starts, starts[1:])]
    print()
    print(f"  gaps between consecutive starts: {len(gaps)}, "
          f"min {min(gaps):.1f} min, max {max(gaps):.1f} min")

    ok = True
    if not (abs(min(gaps) - EXPECTED_MINUTES) < 1.0 and abs(max(gaps) - EXPECTED_MINUTES) < 1.0):
        print(f"  [FAIL] the gaps are not all {EXPECTED_MINUTES:.0f} minutes, so the claim that the "
              "service runs this pass on that interval is not supported")
        ok = False
    if int(starts[-1].group("pid")) not in pids:
        print("  [FAIL] the pid that wrote the last pass is not a running 'agenteyes serve' process, "
              "so these lines cannot be tied to the service running now")
        ok = False
    if not ok:
        return 1

    print(f"  [OK] the INSTALLED service (pid {starts[-1].group('pid')}) ran the housekeeping pass "
          f"{len(starts)} times today, {EXPECTED_MINUTES:.0f} minutes apart, "
          f"reportOnly={flags[0]}, against its own recordings root")
    return 0


if __name__ == "__main__":
    sys.exit(main())
