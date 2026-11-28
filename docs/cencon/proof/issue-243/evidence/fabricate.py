"""Fabricate AgentEyes recordings for the issue #243 proof. Never touches a real library.

usage: python fabricate.py <root> main|mac
"""
import json
import os
import sys
from datetime import datetime, timedelta, timezone

NOW = datetime.now(timezone.utc)


def write(dir_, rel, data):
    p = os.path.join(dir_, rel)
    os.makedirs(os.path.dirname(p), exist_ok=True)
    mode = "wb" if isinstance(data, bytes) else "w"
    with open(p, mode) as f:
        f.write(data)


def recording(root, name, age, mode="video", mic="Microphone (USB Audio)", transcript=None,
              manifest_transcript="transcript.json", keep=False, audio16k=True):
    d = os.path.join(root, name)
    os.makedirs(d, exist_ok=True)
    write(d, "thumb.jpg", b"\x00" * 500)
    m = {
        "Tool": "AgentEyes", "Mode": mode, "Label": name,
        "CreatedUtc": (NOW - timedelta(days=age)).isoformat(),
        "Keep": keep,
    }
    if mode == "shot":
        write(d, "region_200x100.png", b"\x00" * 80_000)
        m["Files"] = ["region_200x100.png"]
    else:
        write(d, "recording.mp4", b"\x00" * 900_000)
        write(d, "system.original.wav", b"\x00" * 700_000)
        write(d, "raw.mp4.ffmpeg.log", b"\x00" * 2_000)
        write(d, "shots/00m12s.png", b"\x00" * 10_000)
        if audio16k:
            write(d, "audio_16k.wav", b"\x00" * 300_000)
        m.update({
            "VideoFile": "recording.mp4",
            "Microphone": mic,
            "Shots": [{"File": "shots/00m12s.png", "OffsetSeconds": 12}],
            "Files": ["recording.mp4", "system.original.wav"],
            "OriginalFiles": ["system.original.wav"],
        })
        if manifest_transcript:
            m["Transcript"] = manifest_transcript
        if transcript is not None:
            write(d, "transcript.json", transcript)
        else:
            m["TranscribeAttempts"] = 1
    write(d, "manifest.json", json.dumps(m, indent=2))


def main():
    root, shape = sys.argv[1], sys.argv[2]
    os.makedirs(root, exist_ok=True)
    if shape == "main":
        # The shape Package.WriteTranscript writes: a JSON array of TranscriptSegment.
        good = json.dumps([{"StartSeconds": 0, "EndSeconds": 2.5, "Text": "hello from the proof"}], indent=2)
        # What Package writes when hosted transcription returns no text (silence, muted mic).
        silent = json.dumps([{"StartSeconds": 0, "EndSeconds": 4.2, "Text": ""}], indent=2)
        recording(root, "ac1-audio-transcript-8d", 8, transcript=good)
        recording(root, "ac2-audio-no-transcript-8d", 8)
        recording(root, "ac3a-audio-empty-transcript-8d", 8, transcript="")
        recording(root, "ac3b-audio-whitespace-transcript-8d", 8, transcript="  \r\n\t  ")
        recording(root, "ac3c-audio-silent-segment-transcript-8d", 8, transcript=silent)
        recording(root, "ac4a-shot-8d", 8, mode="shot")
        recording(root, "ac4b-video-no-audio-8d", 8, mic=None, manifest_transcript=None)
        recording(root, "ac5-audio-no-transcript-366d", 366)
        recording(root, "keep-audio-no-transcript-8d", 8, keep=True)
    elif shape == "mac":
        # The Mac's library (verifier report 550fdac3): every recording 7+ days old, audio, no
        # transcript on disk, TranscribeAttempts 1; for some audio_16k.wav is gone as well.
        for i in range(12):
            recording(root, f"mac-{i:02d}", 7 + i * 5,
                      mic="MacBook Pro Microphone" if i % 2 else "(system)",
                      manifest_transcript="transcript.json" if i % 2 == 0 else None,
                      audio16k=(i % 3 != 0))
    else:
        raise SystemExit(f"unknown shape {shape}")


if __name__ == "__main__":
    main()
