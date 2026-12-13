"""Build a small German/English benchmark set from Tatoeba recordings.

Usage:
    python -I scripts/prepare-bench-data.py <raw_dir> <out_dir>

<raw_dir> must contain the Tatoeba exports (see docs/benchmark.md):
    sentences_with_audio.csv, deu_sentences.tsv, eng_sentences.tsv

Writes <out_dir>/<clip>.wav (16 kHz mono s16) and <out_dir>/<clip>.txt (reference text).
Short clips are single sentences (dictation length). Long clips join five sentences
by one speaker with short pauses, to measure latency on longer dictation.
Needs ffmpeg on PATH. Audio is for local benchmarking only; never commit it.
"""

import csv
import random
import re
import subprocess
import sys
import tempfile
import time
import urllib.request
from collections import defaultdict
from pathlib import Path

LANGS = {"de": "deu", "en": "eng"}
SHORT_PER_LANG = 15
LONG_PER_LANG = 3
SENTENCES_PER_LONG = 5
MIN_WORDS_SHORT = 9
MIN_WORDS_LONG = 6
MAX_PER_SPEAKER = 2
AUDIO_URL = "https://tatoeba.org/audio/download/{}"

csv.field_size_limit(10_000_000)


def load_sentences(path: Path) -> dict[str, str]:
    out = {}
    with path.open(encoding="utf-8") as f:
        for row in csv.reader(f, delimiter="\t", quoting=csv.QUOTE_NONE):
            if len(row) >= 3:
                out[row[0]] = row[2]
    return out


def load_audio_index(path: Path) -> dict[str, list[tuple[str, str]]]:
    """sentence_id -> [(audio_id, username)]"""
    out = defaultdict(list)
    with path.open(encoding="utf-8") as f:
        for row in csv.reader(f, delimiter="\t", quoting=csv.QUOTE_NONE):
            if len(row) >= 3:
                out[row[0]].append((row[1], row[2]))
    return out


def usable(text: str, min_words: int) -> bool:
    return len(text.split()) >= min_words and not re.search(r"\d", text)


def fetch_mp3(audio_id: str, dest: Path) -> None:
    req = urllib.request.Request(AUDIO_URL.format(audio_id), headers={"User-Agent": "scribe-bench/0.1"})
    with urllib.request.urlopen(req, timeout=60) as r:
        dest.write_bytes(r.read())
    time.sleep(0.3)  # be polite to tatoeba.org


def to_wav(inputs: list[Path], dest: Path) -> None:
    """Convert (and if several, concatenate with 0.4 s pauses) into 16 kHz mono s16 WAV."""
    if len(inputs) == 1:
        cmd = ["ffmpeg", "-v", "error", "-y", "-i", str(inputs[0]), "-ac", "1", "-ar", "16000", "-sample_fmt", "s16", str(dest)]
    else:
        cmd = ["ffmpeg", "-v", "error", "-y"]
        for p in inputs:
            cmd += ["-i", str(p)]
        parts = []
        for i in range(len(inputs)):
            parts.append(f"[{i}:a]aformat=sample_rates=16000:channel_layouts=mono,apad=pad_dur=0.4[a{i}]")
        concat_in = "".join(f"[a{i}]" for i in range(len(inputs)))
        parts.append(f"{concat_in}concat=n={len(inputs)}:v=0:a=1[out]")
        cmd += ["-filter_complex", ";".join(parts), "-map", "[out]", "-ac", "1", "-ar", "16000", "-sample_fmt", "s16", str(dest)]
    subprocess.run(cmd, check=True)


def main() -> None:
    raw, out = Path(sys.argv[1]), Path(sys.argv[2])
    out.mkdir(parents=True, exist_ok=True)
    rng = random.Random(42)
    audio = load_audio_index(raw / "sentences_with_audio.csv")
    sources = []

    with tempfile.TemporaryDirectory() as tmp_str:
        tmp = Path(tmp_str)
        for lang, code in LANGS.items():
            sentences = load_sentences(raw / f"{code}_sentences.tsv")
            by_speaker = defaultdict(list)  # username -> [(sentence_id, audio_id, text)]
            for sid, text in sentences.items():
                for audio_id, user in audio.get(sid, []):
                    by_speaker[user].append((sid, audio_id, text))
            speakers = sorted(by_speaker)
            rng.shuffle(speakers)
            print(f"{lang}: {len(speakers)} speakers with audio")

            # Short clips: single long-ish sentences, at most MAX_PER_SPEAKER per speaker.
            short = []
            for user in speakers:
                pool = [x for x in by_speaker[user] if usable(x[2], MIN_WORDS_SHORT)]
                rng.shuffle(pool)
                short += [(user, x) for x in pool[:MAX_PER_SPEAKER]]
            rng.shuffle(short)
            for n, (user, (sid, audio_id, text)) in enumerate(short[:SHORT_PER_LANG], 1):
                clip = f"{lang}-short-{n:02d}"
                mp3 = tmp / f"{audio_id}.mp3"
                fetch_mp3(audio_id, mp3)
                to_wav([mp3], out / f"{clip}.wav")
                (out / f"{clip}.txt").write_text(text, encoding="utf-8")
                sources.append((clip, user, sid, audio_id))
                print(f"  {clip}  {user:<16} {text}")

            # Long clips: five sentences from one speaker, joined.
            longs = 0
            used_speakers = set()
            for user in speakers:
                if longs == LONG_PER_LANG:
                    break
                pool = [x for x in by_speaker[user] if usable(x[2], MIN_WORDS_LONG)]
                if len(pool) < SENTENCES_PER_LONG or user in used_speakers:
                    continue
                rng.shuffle(pool)
                picked = pool[:SENTENCES_PER_LONG]
                longs += 1
                used_speakers.add(user)
                clip = f"{lang}-long-{longs:02d}"
                mp3s = []
                for sid, audio_id, _ in picked:
                    mp3 = tmp / f"{audio_id}.mp3"
                    fetch_mp3(audio_id, mp3)
                    mp3s.append(mp3)
                    sources.append((clip, user, sid, audio_id))
                to_wav(mp3s, out / f"{clip}.wav")
                (out / f"{clip}.txt").write_text(" ".join(x[2] for x in picked), encoding="utf-8")
                print(f"  {clip}  {user:<16} {len(picked)} sentences")

    with (out / "SOURCES.tsv").open("w", encoding="utf-8", newline="") as f:
        w = csv.writer(f, delimiter="\t")
        w.writerow(["clip", "tatoeba_user", "sentence_id", "audio_id"])
        w.writerows(sources)
    print(f"Wrote {len({s[0] for s in sources})} clips to {out}")


if __name__ == "__main__":
    main()
