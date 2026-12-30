# SPDX-FileCopyrightText: 2026 Tapal contributors
# SPDX-License-Identifier: Apache-2.0
"""Original Tapal soft notification tone; no external sample or synth assets.

PCM16 mono, 44.1 kHz, 0.56 seconds. A quiet 660/880 Hz bell pair uses
exponential decay, 12 ms attack and 60 ms release. Regenerate deterministically
with Python 3 standard library: python3 scripts/native/generate-notification-soft-tone.py.
The script writes src/Tapal.Platform/Assets/tapal-soft.wav; no external audio is used.
"""
import math
import struct
import wave
from pathlib import Path

sample_rate = 44100
frames = int(sample_rate * 0.56)
output = bytearray()
for index in range(frames):
    t = index / sample_rate
    attack = min(1.0, t / 0.012)
    release = min(1.0, (0.56 - t) / 0.060)
    decay = math.exp(-5.2 * t)
    oscillation = 0.72 * math.sin(2 * math.pi * 660 * t) + 0.28 * math.sin(2 * math.pi * 880 * t)
    sample = round(32767 * 0.18 * attack * release * decay * oscillation)
    output.extend(struct.pack('<h', max(-32768, min(32767, sample))))
asset_path = Path(__file__).resolve().parents[2] / 'src/Tapal.Platform/Assets/tapal-soft.wav'
asset_path.parent.mkdir(parents=True, exist_ok=True)
with wave.open(str(asset_path), 'wb') as audio:
    audio.setnchannels(1)
    audio.setsampwidth(2)
    audio.setframerate(sample_rate)
    audio.writeframes(output)
