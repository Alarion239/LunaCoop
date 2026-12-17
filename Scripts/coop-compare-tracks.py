#!/usr/bin/env python3
"""coop-compare-tracks.py A/track.csv B/track.csv [vessel-id-prefix]

Compares two players' co-op session tracks (GameData/LunaMultiplayer/Logs/Session-*/track.csv, or the test
harness's coop-track.csv). For every sample where one game replays a vessel (driving=1), the truth is the other
game's own simulation of it (driving=0) at the same game time. Prints, per vessel, how far each game's replay was
from the truth, and the worst moments (game time), so they can be found in events.log and status.log."""
import bisect
import csv
import math
import sys

if len(sys.argv) < 3:
    sys.exit(__doc__)
paths = {'A': sys.argv[1], 'B': sys.argv[2]}
pref = sys.argv[3] if len(sys.argv) > 3 else ''
MAX_GAP = 0.3  # seconds between truth samples to interpolate across (session tracks are 5 per second)


def load(path):
    out = {}
    with open(path, newline='') as f:
        for r in csv.DictReader(f):
            if (r.get('vessel') or '').startswith(pref) and r.get('z') and r.get('driving') is not None:
                out.setdefault(r['vessel'], []).append(r)
    for rows in out.values():
        rows.sort(key=lambda r: float(r['ut']))
    return out


def pos(r):
    return tuple(float(r[c]) for c in 'xyz')


def pct(a, q):
    a = sorted(a)
    return a[min(len(a) - 1, int(q * len(a)))] if a else float('nan')


G = {k: load(p) for k, p in paths.items()}
for vid in sorted(set(G['A']) & set(G['B'])):
    lines = []
    for me, other in (('A', 'B'), ('B', 'A')):
        truth = [r for r in G[other][vid] if r['driving'] == '0' and r['packed'] == '0']
        if not truth:
            continue
        tu = [float(r['ut']) for r in truth]
        errs = []
        for r in G[me][vid]:
            if r['driving'] != '1':
                continue
            t = float(r['ut'])
            i = bisect.bisect_left(tu, t)
            if i == 0 or i >= len(tu) or tu[i] - tu[i - 1] > MAX_GAP:
                continue
            a = (t - tu[i - 1]) / (tu[i] - tu[i - 1])
            p0, p1 = pos(truth[i - 1]), pos(truth[i])
            errs.append((math.dist([p0[k] + a * (p1[k] - p0[k]) for k in range(3)], pos(r)), t))
        if errs:
            e = [x for x, _ in errs]
            worst = sorted(errs, reverse=True)[:3]
            lines.append(f"  {me} replays it: n={len(e)} error mean={sum(e) / len(e):.2f} m p95={pct(e, .95):.2f} "
                         f"max={max(e):.2f}; worst at ut " + ", ".join(f"{t:.1f} ({x:.1f} m)" for x, t in worst))
    if lines:
        print(f"vessel {vid}")
        print("\n".join(lines))
