"""Synthesize the RingHawk ringtone: an original, bouncy marimba/bell motif."""
import os
import math, struct, wave, sys

SR = int(os.environ.get("RH_SR", "44100"))  # RingHawk ships the long sounds at a lower rate to keep the app small
EIGHTH = 0.19  # seconds per eighth note (~158 BPM feel)

def freq(note):
    names = {'C':0,'D':2,'E':4,'F':5,'G':7,'A':9,'B':11}
    n, octv = note[0], int(note[-1])
    semis = names[n] + (1 if '#' in note else 0) + (octv + 1) * 12
    return 440.0 * 2 ** ((semis - 69) / 12)

def mallet(f, dur, vol):
    """Marimba-ish tone: fundamental + bright bell partials, quick attack, exp decay."""
    n = int(SR * dur)
    out = []
    for i in range(n):
        t = i / SR
        att = min(1.0, t / 0.004)
        body = math.exp(-t * 5.5)
        ping = math.exp(-t * 22)
        s = (math.sin(2*math.pi*f*t) * body
             + 0.35 * math.sin(2*math.pi*f*2*t) * math.exp(-t*9)
             + 0.22 * math.sin(2*math.pi*f*3.99*t) * ping
             + 0.08 * math.sin(2*math.pi*f*9.2*t) * math.exp(-t*40))
        out.append(s * att * vol)
    return out

def pad(f, dur, vol):
    n = int(SR * dur)
    out = []
    for i in range(n):
        t = i / SR
        env = min(1.0, t / 0.03) * math.exp(-t * 1.8)
        out.append((math.sin(2*math.pi*f*t) + 0.25*math.sin(2*math.pi*f*2*t)) * env * vol)
    return out

# "Way-lo! Way-lo!" call, playful answer, landing on an open note so it loops naturally.
melody = [('G5',1),('C6',1),(None,1),('G5',1),('C6',1),(None,1),
          ('E6',.5),('D6',.5),('C6',1),('A5',2),(None,4)]
bass = [('C4',6),('F4',8)]  # soft harmony underneath, in eighths

phrase_len = sum(b for _, b in melody) * EIGHTH
repeats = 3
total = int(SR * (phrase_len * repeats + 1.2))
buf = [0.0] * total

def mix(samples, start):
    s0 = int(start * SR)
    for i, v in enumerate(samples):
        if s0 + i < total:
            buf[s0 + i] += v

for r in range(repeats):
    base = r * phrase_len
    t = base
    for note, beats in melody:
        if note:
            mix(mallet(freq(note), 1.2, 0.55), t)
            mix(mallet(freq(note) / 2, 0.6, 0.12), t)  # octave-down warmth
        t += beats * EIGHTH
    t = base
    for note, beats in bass:
        mix(pad(freq(note), beats * EIGHTH + 0.4, 0.18), t)
        t += beats * EIGHTH

peak = max(abs(v) for v in buf) or 1.0
gain = 0.89 / peak
out_path = sys.argv[1]
with wave.open(out_path, 'wb') as w:
    w.setnchannels(1); w.setsampwidth(2); w.setframerate(SR)
    w.writeframes(b''.join(struct.pack('<h', int(max(-1, min(1, v * gain)) * 32767)) for v in buf))
print(f"wrote {out_path}: {total/SR:.2f}s")
