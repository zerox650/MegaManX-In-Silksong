#!/usr/bin/env python3
"""Parse Godot .tscn SpriteFrames into (texture file, atlas region) per animation.

Usage: python parse_tscn_anims.py <EntityPlayer_X.tscn|EntityPlayer_Zero.tscn> [anim names...]
"""
import re
import sys
from pathlib import Path

def parse(path, wanted):
    txt = Path(path).read_text(encoding='utf-8')

    # ext resources: id -> file path
    exts = {}
    for m in re.finditer(r'\[ext_resource path="res://([^"]+)" type="Texture" id=(\d+)\]', txt):
        exts[m.group(2)] = m.group(1)

    # sub resources: id -> dict of props (AtlasTexture)
    subs = {}
    for m in re.finditer(r'\[sub_resource type="(\w+)" id=(\d+)\]\n(.*?)(?=\n\[)', txt, re.S):
        typ, sid, body = m.groups()
        d = {'type': typ}
        for line in body.splitlines():
            mm = re.match(r'(\S+) = (.+)', line)
            if mm:
                d[mm.group(1)] = mm.group(2).strip()
        subs[sid] = d

    def region_of(sid, depth=0):
        """Resolve nested AtlasTexture to (file, x, y, w, h)."""
        if sid not in subs or depth > 8:
            return None
        s = subs[sid]
        if s['type'] == 'AtlasTexture':
            src = s.get('atlas', '')
            em = re.match(r'ExtResource\( (\d+) \)', src)
            if em:
                f = exts.get(em.group(1), '?')
                rm = re.match(r'Rect2\(\s*([-\d.]+),\s*([-\d.]+),\s*([\d.]+),\s*([\d.]+)\s*\)',
                              s.get('region', ''))
                if rm:
                    return (f,) + tuple(int(float(v)) for v in rm.groups())
                return (f, 0, 0, 0, 0)
            sm = re.match(r'SubResource\( (\d+) \)', src)
            return region_of(sm.group(1) if sm else None, depth + 1)
        return None

    # SpriteFrames animation dicts (frames list + name + speed)
    anims = []
    for m in re.finditer(r'\{\n"frames": \[(.*?)\],\n"loop": (?:true|false),\n"name": "([^"]+)",\n"speed": ([\d.]+)\n\}', txt, re.S):
        frames, name, speed = m.group(1), m.group(2), m.group(3)
        sids = re.findall(r'SubResource\( (\d+) \)', frames)
        anims.append((name, float(speed), sids))

    for name, speed, sids in anims:
        if wanted and name not in wanted:
            continue
        print(f'--- {name} (speed={speed}, {len(sids)} frames) ---')
        for i, sid in enumerate(sids):
            r = region_of(sid)
            if r is None:
                print(f'  [{i}] SubResource({sid}) unresolved type={subs.get(sid,{}).get("type")}')
            else:
                print(f'  [{i}] {Path(r[0]).name} region=({r[1]},{r[2]},{r[3]},{r[4]})')

if __name__ == '__main__':
    args = sys.argv[1:]
    path = args[0]
    parse(path, set(args[1:]) if len(args) > 1 else None)
