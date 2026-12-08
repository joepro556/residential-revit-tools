"""Semantic diff of two registry JSON files on the sections the graph editor owns.
Usage: diff_registry.py a.json b.json [max]"""
import json, sys

SECTIONS = ['Options', 'SubOptions', 'Groups', 'GraphLayout']
a = json.load(open(sys.argv[1], encoding='utf-8'))
b = json.load(open(sys.argv[2], encoding='utf-8'))
limit = int(sys.argv[3]) if len(sys.argv) > 3 else 25
diffs = []

def norm(v):
    if isinstance(v, float) and v.is_integer(): return int(v)
    return v

def walk(x, y, path):
    if len(diffs) >= limit: return
    if isinstance(x, dict) and isinstance(y, dict):
        for k in x.keys() | y.keys():
            if k not in x: diffs.append(f'{path}.{k}: missing in A (B={json.dumps(y[k])[:80]})'); continue
            if k not in y: diffs.append(f'{path}.{k}: missing in B (A={json.dumps(x[k])[:80]})'); continue
            walk(x[k], y[k], f'{path}.{k}')
    elif isinstance(x, list) and isinstance(y, list):
        if len(x) != len(y): diffs.append(f'{path}: length {len(x)} vs {len(y)}')
        for i, (p, q) in enumerate(zip(x, y)): walk(p, q, f'{path}[{i}]')
    else:
        if norm(x) != norm(y): diffs.append(f'{path}: {json.dumps(x)[:80]} vs {json.dumps(y)[:80]}')

for s in SECTIONS:
    walk(a.get(s), b.get(s), s)
if diffs:
    print(f'DIFFERENT ({len(diffs)}{"+" if len(diffs) >= limit else ""}):')
    for d in diffs: print('  ', d)
    sys.exit(1)
print('IDENTICAL on', ', '.join(SECTIONS))
