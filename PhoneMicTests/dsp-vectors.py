# Independent reference for the equalizer curve (RBJ cookbook filters), used by the tests of both apps.
# It computes the curve of several equalizer settings straight from the textbook formulas and writes
# dsp-vectors.json here and into the Android project's test resources. Both apps' tests then check
# that their own equalizer gives the same curve, within 0.05 dB.
# Run it again only when the equalizer design changes:  python dsp-vectors.py
import json, math, cmath, os

# One biquad of the curve, normalised so a0 = 1. Returns ([b0, b1, b2], [a1, a2]).
# The first band is a low shelf, the last a high shelf, the others peaks; gain is limited to
# +-12 dB, the frequency to 20 Hz .. 0.45 x rate and the width (Q) to 0.3 .. 6, as in the apps.
def design(rate, f, gain, width, low, high):
    A = 10 ** (max(-12, min(12, gain)) / 40)
    w = 2 * math.pi * max(20, min(rate * 0.45, f)) / rate
    cs, alpha = math.cos(w), math.sin(w) / (2 * max(0.3, min(6, width)))
    if low or high:
        r = 2 * math.sqrt(A) * alpha
        if low:
            a0 = (A + 1) + (A - 1) * cs + r
            b = [A * ((A + 1) - (A - 1) * cs + r), 2 * A * ((A - 1) - (A + 1) * cs), A * ((A + 1) - (A - 1) * cs - r)]
            a = [-2 * ((A - 1) + (A + 1) * cs), (A + 1) + (A - 1) * cs - r]
        else:
            a0 = (A + 1) - (A - 1) * cs + r
            b = [A * ((A + 1) + (A - 1) * cs + r), -2 * A * ((A - 1) + (A + 1) * cs), A * ((A + 1) + (A - 1) * cs - r)]
            a = [2 * ((A - 1) - (A + 1) * cs), (A + 1) - (A - 1) * cs - r]
    else:
        a0 = 1 + alpha / A
        b = [1 + alpha * A, -2 * cs, 1 - alpha * A]
        a = [-2 * cs, 1 - alpha / A]
    return [x / a0 for x in b], [x / a0 for x in a]
# The whole curve's gain in dB at one frequency: the sum of every band's response there.
# Bands at 0 dB are skipped, as the apps skip them.
def response(rate, fs, gs, ws, probe):
    z = cmath.exp(-1j * 2 * math.pi * probe / rate)
    total = 0.0
    for i, (f, g, q) in enumerate(zip(fs, gs, ws)):
        if g == 0: continue
        b, a = design(rate, f, g, q, i == 0, i == len(fs) - 1)
        h = (b[0] + b[1] * z + b[2] * z * z) / (1 + a[0] * z + a[1] * z * z)
        total += 20 * math.log10(abs(h))
    return total
# The settings checked: the apps' six default band frequencies with several gain sets, plus two unusual
# layouts (odd frequencies and widths, and a 16 kHz sample rate).
F = [80, 250, 800, 2500, 6000, 12000]; Q = [0.7, 1, 1, 1, 1, 0.7]
sets = [(48000, F, g, Q) for g in ([-6, -2, 0, 3, 2, 0], [3, 2, 0, 0, -2, -1], [0, 0, 0, 1, 4, 4], [-12, -4, 0, 0, 0, 0], [-12, -3, 3, 4, -3, -12])]
sets.append((48000, [60, 180, 1000, 3200, 7000, 14000], [4.5, -3, 2.5, -7, 6, -2], [0.5, 2.5, 0.4, 4, 1.3, 1.0]))
sets.append((16000, [100, 300, 700, 1500, 3000, 6000], [-9, 3, 0, 5, -4, 2], [0.7, 1.4, 1, 0.6, 2, 0.7]))
# Probe each setting at fixed frequencies below 0.45 x the sample rate.
cases = []
for rate, fs, gs, ws in sets:
    probes = [p for p in (40, 80, 150, 250, 500, 800, 1200, 2500, 4000, 6000, 9000, 12000, 16000, 20000) if p < rate * 0.45]
    cases.append({"rate": rate, "frequencies": fs, "gains": gs, "widths": ws, "probe": probes,
                  "expected": [round(response(rate, fs, gs, ws, p), 4) for p in probes]})
text = json.dumps({"about": "Equalizer curve in dB at the probe frequencies; both apps must match within 0.05 dB. Written by PhoneMicTests/dsp-vectors.py.", "cases": cases}, indent=1)
# Write the file next to this script and, if the Android project is beside it, into its test resources.
here = os.path.dirname(os.path.abspath(__file__))
targets = [os.path.join(here, 'dsp-vectors.json'),
           os.path.join(here, '..', 'PhoneMicAndroid', 'app', 'src', 'test', 'resources', 'dsp-vectors.json')]
for path in targets:
    if os.path.isdir(os.path.dirname(path)):
        open(path, 'w', newline='\n').write(text + '\n')
        print('written', os.path.normpath(path))
