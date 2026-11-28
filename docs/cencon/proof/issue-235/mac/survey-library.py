#!/usr/bin/env python3
"""Issue #235 - a READ-ONLY survey of this machine's own AgentEyes library.

It answers one question the fabricated harness cannot: what the v1.13.0 housekeeping defaults would
do to the recordings that are really on this Mac. It opens each manifest.json, reads CreatedUtc,
Keep and Transcript, and counts the set the large-file tier would act on. It never writes, renames
or deletes anything, and it prints no file name that is not already a timestamp.

Run it directly, or through run-mac-proof.sh which scrubs the home path out of the output.
"""

import datetime
import json
import os
import sys

ROOT = os.path.expanduser("~/Movies/AgentEyes")      # AppDataPaths.RecordingsRoot on macOS
LARGE_FILE_DAYS = 7                                   # HousekeepingSettings.KeepVideoDays default
DELETE_RECORDING_DAYS = 365                           # HousekeepingSettings.DeleteRecordingDays default

# The names the large-file tier takes, from HousekeepingPlan: the keeper, the composition inputs,
# the preserved originals the manifest names, the extracted frames and the ffmpeg logs.
KEEPER = ("recording.mp4", "audio.wav")
INPUTS = ("raw.mp4", "screen.mp4", "camera.mp4", "system.wav", "mic.wav")


def main() -> int:
    if not os.path.isdir(ROOT):
        print(f"no recordings root at {ROOT} - nothing to survey")
        return 0

    now = datetime.datetime.now(datetime.timezone.utc)
    total = old = pinned = no_transcript = no_fallback = 0
    doomed_bytes = 0
    whole_delete = 0
    oldest = []

    for name in sorted(os.listdir(ROOT)):
        d = os.path.join(ROOT, name)
        manifest = os.path.join(d, "manifest.json")
        if not os.path.isdir(d) or not os.path.exists(manifest):
            continue
        total += 1
        try:
            with open(manifest, encoding="utf-8-sig") as f:
                m = json.load(f)
        except Exception as ex:                      # noqa: BLE001 - a bad manifest is a fact to report
            print(f"  {name}: manifest unreadable ({ex})")
            continue

        created = (m.get("CreatedUtc") or "").replace("Z", "+00:00")
        try:
            when = datetime.datetime.fromisoformat(created)
            if when.tzinfo is None:
                when = when.replace(tzinfo=datetime.timezone.utc)
            age = (now - when).days
        except ValueError:
            print(f"  {name}: CreatedUtc is not a date, so it has no age")
            continue

        if m.get("Keep"):
            pinned += 1
            continue
        if age < LARGE_FILE_DAYS:
            continue
        old += 1

        transcript = m.get("Transcript")
        files = [f for f in os.listdir(d) if os.path.isfile(os.path.join(d, f))]
        if not (transcript and os.path.exists(os.path.join(d, transcript))):
            no_transcript += 1
            if "audio_16k.wav" not in files:
                no_fallback += 1
        if age >= DELETE_RECORDING_DAYS:
            whole_delete += 1

        for f in files:
            if f in KEEPER or f in INPUTS or f in m.get("OriginalFiles", []) or f.endswith(".ffmpeg.log"):
                doomed_bytes += os.path.getsize(os.path.join(d, f))
        shots = os.path.join(d, "shots")
        if os.path.isdir(shots):
            for f in os.listdir(shots):
                p = os.path.join(shots, f)
                if f.startswith("frame_") and os.path.isfile(p):
                    doomed_bytes += os.path.getsize(p)
        oldest.append((age, name, transcript is not None))

    print(f"recordings root                              : {ROOT}")
    print(f"recordings with a manifest                   : {total}")
    print(f"pinned (manifest Keep - never cleaned)       : {pinned}")
    print(f"unpinned and >= {LARGE_FILE_DAYS} days old (large-file tier) : {old}")
    print(f"  of those with NO transcript on disk        : {no_transcript}")
    print(f"  of those with no audio_16k.wav either      : {no_fallback}")
    print(f"unpinned and >= {DELETE_RECORDING_DAYS} days old (whole-recording tier): {whole_delete}")
    print(f"bytes the large-file tier would delete       : {doomed_bytes:,}")
    print()
    print("the five oldest in the large-file set:")
    for age, name, has_transcript_field in sorted(oldest, reverse=True)[:5]:
        print(f"  {name}  age={age}d  manifest names a transcript: {has_transcript_field}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
