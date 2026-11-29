#!/usr/bin/env python3
"""Issue #235 - a READ-ONLY survey of this machine's own AgentEyes library.

It answers one question the fabricated harness cannot: what the v1.13.0 housekeeping defaults would
do to the recordings that are really on this Mac. It opens each manifest.json, reads CreatedUtc,
Keep and Transcript, and measures the set the large-file tier would act on. It never writes, renames
or deletes anything.

WHAT IT MAY PRINT, and why it is so careful (Review Gate on PR #242): this output is committed to a
public repository, so it carries no recording name, no exact count and no exact byte total - that is
the owner's private operating history. It prints PROPORTIONS of the library and totals rounded to a
coarse bucket, which is all the finding needs: what fraction of the real library the tier would act
on, and roughly how much. Anything sharper belongs on the machine, not in the proof.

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


def has_usable_transcript(d: str, m: dict) -> bool:
    """The product's own rule (HousekeepingPlan.HasUsableTranscript / IsUsableTranscriptJson, PR
    #245): the manifest names a transcript, it is on disk, it is more than 0 bytes, and it
    deserializes to segments with non-blank text. Anything weaker is not a transcript the
    housekeeper will expire a recording down to."""
    named = m.get("Transcript")
    if not named:
        return False
    path = os.path.join(d, named)
    if not os.path.isfile(path) or os.path.getsize(path) == 0:
        return False
    try:
        with open(path, encoding="utf-8-sig") as f:
            segments = json.load(f)
    except Exception:                                # noqa: BLE001 - unreadable is not usable
        return False
    return isinstance(segments, list) and any(
        isinstance(x, dict) and (x.get("Text") or "").strip() for x in segments)


def has_audio_to_transcribe(m: dict) -> bool:
    """The product's own rule (HousekeepingPlan.HasAudioToTranscribe, PR #245). False for a native
    screen recording with no microphone and no audio file: nothing to transcribe, ever. Those
    recordings are the ones the transcript guard does NOT cover, so the large-file tier still takes
    their video at 7 days and leaves a manifest and a thumbnail."""
    mode = (m.get("Mode") or "").lower()
    if mode == "shot":
        return False
    native_screen_video = (mode == "video" and not m.get("Imported")
                           and (m.get("VideoFile") or "").lower() == "recording.mp4")
    no_audio_source = not (m.get("Microphone") or "").strip() and not (m.get("AudioFile") or "").strip()
    return not (native_screen_video and no_audio_source)


def main() -> int:
    if not os.path.isdir(ROOT):
        print(f"no recordings root at {ROOT} - nothing to survey")
        return 0

    now = datetime.datetime.now(datetime.timezone.utc)
    total = old = pinned = no_transcript = no_fallback = 0
    guarded = unguarded = 0
    doomed_bytes = unguarded_bytes = 0
    whole_delete = 0
    ages = []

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
            # Neither the name nor the exception's message: a message from open() carries the path,
            # and this output is committed to a public repository. The position in the sorted listing
            # is enough to find it on the machine.
            print(f"  manifest {total} of the listing is unreadable ({type(ex).__name__})")
            continue

        created = (m.get("CreatedUtc") or "").replace("Z", "+00:00")
        try:
            when = datetime.datetime.fromisoformat(created)
            if when.tzinfo is None:
                when = when.replace(tzinfo=datetime.timezone.utc)
            age = (now - when).days
        except ValueError:
            print(f"  manifest {total} of the listing has a CreatedUtc that is not a date, so it has "
                  "no age")
            continue

        if m.get("Keep"):
            pinned += 1
            continue
        if age < LARGE_FILE_DAYS:
            continue
        old += 1

        transcript = m.get("Transcript")
        files = [f for f in os.listdir(d) if os.path.isfile(os.path.join(d, f))]
        usable = has_usable_transcript(d, m)
        if not usable:
            no_transcript += 1
            if "audio_16k.wav" not in files:
                no_fallback += 1
            # Which side of PR #245's line it falls on: kept whole, or still stripped at 7 days.
            if has_audio_to_transcribe(m):
                guarded += 1
            else:
                unguarded += 1
        if age >= DELETE_RECORDING_DAYS:
            whole_delete += 1

        mine = 0
        for f in files:
            if f in KEEPER or f in INPUTS or f in m.get("OriginalFiles", []) or f.endswith(".ffmpeg.log"):
                mine += os.path.getsize(os.path.join(d, f))
        shots = os.path.join(d, "shots")
        if os.path.isdir(shots):
            for f in os.listdir(shots):
                p = os.path.join(shots, f)
                if f.startswith("frame_") and os.path.isfile(p):
                    mine += os.path.getsize(p)
        doomed_bytes += mine
        if not usable and not has_audio_to_transcribe(m):
            unguarded_bytes += mine
        # The name is deliberately NOT carried into this list: a value that is never held cannot be
        # printed by a later edit of the reporting code below.
        ages.append((age, transcript is not None))

    print(f"recordings root                                 : {ROOT}")
    print(f"recordings with a manifest                      : {bucket(total)}")
    print(f"pinned (manifest Keep - never cleaned)          : {share(pinned, total)}")
    print(f"unpinned and >= {LARGE_FILE_DAYS} days old (large-file tier)    : {share(old, total)}")
    print(f"  of those with NO usable transcript            : {share(no_transcript, old)}")
    print(f"  of those with no audio_16k.wav to redo it from: {share(no_fallback, old)}")
    print()
    print("of the ones with no usable transcript, which side of PR #245's guard they fall on:")
    print(f"  kept whole (there is audio to transcribe)     : {share(guarded, no_transcript)}")
    print(f"  STILL stripped at 7 days (no audio, ever)     : {share(unguarded, no_transcript)}")
    print(f"  size of the files that would still be taken   : {size(unguarded_bytes)}")
    print(f"unpinned and >= {DELETE_RECORDING_DAYS} days old (whole-recording tier): {share(whole_delete, total)}")
    print(f"size of the files the tier would take before #245: {size(doomed_bytes)}")
    print(f"oldest recording in the large-file set          : {max((a for a, _ in ages), default=0)} days")
    print(f"any of them naming a transcript in the manifest : "
          f"{'yes' if any(named for _, named in ages) else 'no'}")
    print()
    print("No recording name, exact count or exact byte total is printed: see the note at the top of")
    print("this script. The proportions above are what the finding rests on.")
    return 0


def bucket(n: int) -> str:
    """A count as a coarse range, never the exact number."""
    if n == 0:
        return "none"
    lo = (n // 50) * 50
    return f"between {lo} and {lo + 50}" if lo else "fewer than 50"


def share(part: int, whole: int) -> str:
    """A subset as a proportion of its set, never a count."""
    if whole == 0:
        return "none (the set is empty)"
    if part == 0:
        return "none of them (0%)"
    if part == whole:
        return "ALL of them (100%)"
    return f"{round(100.0 * part / whole)}% of them"


def size(total_bytes: int) -> str:
    """A byte total rounded to the nearest GB, never the exact figure."""
    gb = total_bytes / 1_000_000_000.0
    return "under 1 GB" if gb < 1 else f"about {gb:.0f} GB (GB = 10^9 bytes)"


if __name__ == "__main__":
    sys.exit(main())
