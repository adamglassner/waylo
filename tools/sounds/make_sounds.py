"""RingHawk outgoing-call tone and new-message notification, same palette as the ringtone."""
import math, struct, wave, sys, os

SR = int(os.environ.get("RH_SR", "44100"))  # RingHawk ships the long sounds at a lower rate to keep the app small

def freq(note):
    names = {'C':0,'D':2,'E':4,'F':5,'G':7,'A':9,'B':11}
    semis = names[note[0]] + (1 if '#' in note else 0) + (int(note[-1]) + 1) * 12
    return 440.0 * 2 ** ((semis - 69) / 12)

def soft_bell(f, dur, vol, decay=4.0):
    """Mellower cousin of the ringtone mallet: rounder, less ping."""
    out = []
    for i in range(int(SR * dur)):
        t = i / SR
        att = min(1.0, t / 0.012)
        s = (math.sin(2*math.pi*f*t) * math.exp(-t*decay)
             + 0.25 * math.sin(2*math.pi*f*2*t) * math.exp(-t*decay*1.8)
             + 0.10 * math.sin(2*math.pi*f*3.99*t) * math.exp(-t*18))
        out.append(s * att * vol)
    return out

def mallet(f, dur, vol):
    out = []
    for i in range(int(SR * dur)):
        t = i / SR
        att = min(1.0, t / 0.003)
        s = (math.sin(2*math.pi*f*t) * math.exp(-t*6)
             + 0.35 * math.sin(2*math.pi*f*2*t) * math.exp(-t*10)
             + 0.25 * math.sin(2*math.pi*f*3.99*t) * math.exp(-t*24)
             + 0.10 * math.sin(2*math.pi*f*9.2*t) * math.exp(-t*45))
        out.append(s * att * vol)
    return out

def bloop(f0, f1, dur, vol):
    """Quick upward water-drop glide."""
    out, phase = [], 0.0
    n = int(SR * dur)
    for i in range(n):
        t = i / SR
        k = i / n
        f = f0 * (f1 / f0) ** (k ** 0.6)
        phase += 2 * math.pi * f / SR
        env = min(1.0, t / 0.004) * math.exp(-t * 18)
        out.append(math.sin(phase) * env * vol)
    return out

def render(events, length, path):
    buf = [0.0] * int(SR * length)
    for start, samples in events:
        s0 = int(start * SR)
        for i, v in enumerate(samples):
            if s0 + i < len(buf):
                buf[s0 + i] += v
    peak = max(abs(v) for v in buf) or 1.0
    g = 0.85 / peak
    # short fade-out so nothing clicks at the end
    fade = int(SR * 0.05)
    for i in range(fade):
        buf[-1 - i] *= i / fade
    with wave.open(path, 'wb') as w:
        w.setnchannels(1); w.setsampwidth(2); w.setframerate(SR)
        w.writeframes(b''.join(struct.pack('<h', int(max(-1, min(1, v * g)) * 32767)) for v in buf))
    print(f"wrote {path}: {length:.2f}s")

out_dir = sys.argv[1]

# --- Outgoing call: the "Way-lo" two-note call, soft and patient, looping every 2.5s.
# Every second cycle adds a little lift (E6) so it stays friendly instead of droning.
ev, cycle = [], 2.5
for r in range(4):
    t = r * cycle
    ev.append((t,        soft_bell(freq('G5'), 1.4, 0.45)))
    ev.append((t + 0.22, soft_bell(freq('C6'), 1.6, 0.50)))
    ev.append((t,        soft_bell(freq('C4'), 1.6, 0.14, decay=2.5)))
    if r % 2 == 1:
        ev.append((t + 0.44, soft_bell(freq('E6'), 1.4, 0.32)))
render(ev, 4 * cycle, os.path.join(out_dir, 'ringhawk-outgoing-call.wav'))

# --- New message: droplet "bloop" up into a bright two-note sparkle. Under a second.
ev = [
    (0.00, bloop(520, 1050, 0.16, 0.55)),
    (0.09, mallet(freq('G6'), 0.7, 0.45)),
    (0.19, mallet(freq('C7'), 0.7, 0.38)),
    (0.09, soft_bell(freq('C5'), 0.6, 0.10)),
]
render(ev, 0.9, os.path.join(out_dir, 'ringhawk-new-message.wav'))
