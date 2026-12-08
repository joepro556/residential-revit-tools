"""Pull the Logic Graph SPA's localStorage blob(s) out of WebView2's LevelDB files.
Scans every %LOCALAPPDATA%\Temp\*\CTR\LogicGraph\WebView2 folder for the key
'ctr_graph_data_v5' and writes each distinct valid JSON value to the scratchpad."""
import os, glob, json, hashlib, sys

root = os.path.join(os.environ['LOCALAPPDATA'], 'Temp')
out_dir = sys.argv[1]
os.makedirs(out_dir, exist_ok=True)
key = b'ctr_graph_data_v5'
found = {}

def extract(buf, start, wide):
    # balanced-brace scan from start; wide = UTF-16LE (2 bytes per char)
    step = 2 if wide else 1
    depth = 0; i = start; in_str = False; esc = False
    while i < len(buf):
        ch = buf[i]
        if wide and buf[i+1] != 0:
            return None
        if in_str:
            if esc: esc = False
            elif ch == 0x5C: esc = True
            elif ch == 0x22: in_str = False
        else:
            if ch == 0x22: in_str = True
            elif ch == 0x7B: depth += 1
            elif ch == 0x7D:
                depth -= 1
                if depth == 0:
                    raw = buf[start:i+1]
                    return raw.decode('utf-16-le') if wide else raw.decode('latin-1')
        i += step
    return None

files = glob.glob(os.path.join(root, '*', 'CTR', 'LogicGraph', 'WebView2', '**', 'Local Storage', 'leveldb', '*'), recursive=True)
for f in files:
    try: buf = open(f, 'rb').read()
    except Exception: continue
    pos = 0
    while True:
        pos = buf.find(key, pos)
        if pos < 0: break
        pos += len(key)
        # value follows within a few bytes; try both encodings at the first '{'
        for wide in (False, True):
            j = buf.find(b'{', pos, pos + 64)
            if j < 0: continue
            txt = extract(buf, j, wide)
            if not txt: continue
            try:
                obj = json.loads(txt)
            except Exception:
                continue
            if not isinstance(obj, dict) or not (obj.get('Options') or obj.get('nodes')): continue
            h = hashlib.md5(txt.encode('utf-8')).hexdigest()[:8]
            if h in found: continue
            found[h] = (f, len(txt), sorted(obj.keys()))
            with open(os.path.join(out_dir, f'graph_{h}.json'), 'w', encoding='utf-8') as w:
                w.write(txt)
            break

for h, (f, n, keys) in sorted(found.items(), key=lambda kv: -kv[1][1]):
    print(h, n, 'bytes', os.path.getmtime(f), keys, '\n   ', f)
print('total', len(found))
