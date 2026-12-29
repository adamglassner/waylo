"""RingHawk end-call tone: the 'Way-lo' call flipped downward, settling home. ~1.2s."""
import math, struct, wave, sys, os

SR = int(os.environ.get("RH_SR", "44100"))  # RingHawk ships the long sounds at a lower rate to keep the app small

def freq(note):
    names = {'C':0,'D':2,'E':4,'F':5,'G':7,'A':9,'B':11}
    semis = names[note[0]] + (1 if '#' in note else 0) + (int(note[-1]) + 1) * 12
    return 440.0 * 2 ** ((semis - 69) / 12)

def soft_bell(f, dur, vol, decay=4.0):
    out = []
    for i in range(int(SR * dur)):
        t = i / SR
        att = min(1.0, t / 0.01)
        s = (math.sin(2*math.pi*f*t) * math.exp(-t*decay)
             + 0.25 * math.sin(2*math.pi*f*2*t) * math.exp(-t*decay*1.8)
             + 0.12 * math.sin(2*math.pi*f*3.99*t) * math.exp(-t*18))
        out.append(s * att * vol)
    return out

events = [
    (0.00, soft_bell(freq('C6'), 0.9, 0.50, decay=5.5)),
    (0.16, soft_bell(freq('G5'), 0.9, 0.48, decay=5.0)),
    (0.32, soft_bell(freq('C5'), 1.0, 0.46, decay=3.6)),
    (0.32, soft_bell(freq('C4'), 1.0, 0.16, decay=3.0)),
]
length = 1.3
buf = [0.0] * int(SR * length)
for start, samples in events:
    s0 = int(start * SR)
    for i, v in enumerate(samples):
        if s0 + i < len(buf):
            buf[s0 + i] += v
fade = int(SR * 0.08)
for i in range(fade):
    buf[-1 - i] *= i / fade
g = 0.85 / (max(abs(v) for v in buf) or 1.0)
path = os.path.join(sys.argv[1], 'ringhawk-end-call.wav')
with wave.open(path, 'wb') as w:
    w.setnchannels(1); w.setsampwidth(2); w.setframerate(SR)
    w.writeframes(b''.join(struct.pack('<h', int(max(-1, min(1, v * g)) * 32767)) for v in buf))
print(f"wrote {path}: {length:.2f}s")
