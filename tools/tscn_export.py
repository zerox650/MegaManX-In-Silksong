#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
X6 基准：把 Code Red (Godot) 的 .tscn / .gd 角色数据机械导出成 JSON。

这是「源码转译」的数据层，不是按功能重写：
  - SpriteFrames: 每个动画的帧序列（含 AtlasTexture region）+ speed + loop
  - AnimationPlayer: 每条轨道的 times/values（含 Hitbox position/extents/disabled、
    剑光层 animation/visible、Sprite:frame、method 轨道 _can_combo）
  - 节点默认坐标（Projectile_Spawn_Point / CollisionShape2D extents）
  - EntityPlayer.gd 里的状态枚举与关键常量（原文 + 行号，便于复核）

输出 assets/data/x6_x.json, x6_zero.json, x6_player.json
用法: python tools/tscn_export.py
"""
import json
import os
import re

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
REF = os.path.join(os.path.dirname(ROOT), 'refs', 'Mega-Man-X-Code-Red', 'Godot Project')
SCENES = os.path.join(REF, 'nodes', 'entity', 'Players')
OUT = os.path.join(ROOT, 'assets', 'data')

# ---------------------------------------------------------------- Godot 值解析

TOK = re.compile(r'''
    \s*(?:
      (?P<num>-?\d+\.?\d*(?:[eE][-+]?\d+)?)
    | (?P<str>"(?:[^"\\]|\\.)*")
    | (?P<ident>[A-Za-z_][A-Za-z0-9_]*)
    | (?P<punc>[\[\]{}(),:])
    )
''', re.X)


class Call:
    __slots__ = ('name', 'args')

    def __init__(self, name, args):
        self.name, self.args = name, args

    def __repr__(self):
        return 'Call(%s,%r)' % (self.name, self.args)


def tokenize(s):
    out, pos = [], 0
    while pos < len(s):
        m = TOK.match(s, pos)
        if not m:
            pos += 1
            continue
        pos = m.end()
        kind = m.lastgroup
        out.append((kind, m.group(kind)))
    return out


def parse_value(toks, i):
    if i >= len(toks):
        return None, i
    k, v = toks[i]
    if k == 'num':
        return (float(v) if ('.' in v or 'e' in v.lower()) else int(v)), i + 1
    if k == 'str':
        return json.loads(v), i + 1
    if k == 'ident':
        if v == 'true':
            return True, i + 1
        if v == 'false':
            return False, i + 1
        if v == 'null':
            return None, i + 1
        if i + 1 < len(toks) and toks[i + 1] == ('punc', '('):
            args, j = parse_seq(toks, i + 2, ')')
            return Call(v, args), j
        return v, i + 1
    if v == '[':
        seq, j = parse_seq(toks, i + 1, ']')
        return seq, j
    if v == '{':
        d, j = parse_dict(toks, i + 1)
        return d, j
    return v, i + 1


def parse_seq(toks, i, close):
    seq = []
    while i < len(toks):
        if toks[i] == ('punc', close):
            return seq, i + 1
        if toks[i] == ('punc', ','):
            i += 1
            continue
        val, j = parse_value(toks, i)
        if j == i:
            i += 1
        else:
            seq.append(val)
            i = j
    return seq, i


def parse_dict(toks, i):
    d = {}
    while i < len(toks):
        if toks[i] == ('punc', '}'):
            return d, i + 1
        if toks[i] == ('punc', ','):
            i += 1
            continue
        k, j = parse_value(toks, i)
        i = j
        if i < len(toks) and toks[i] == ('punc', ':'):
            i += 1
        val, j = parse_value(toks, i)
        d[str(k)] = val
        i = j
    return d, i


def plain(v):
    """Godot 值 -> 纯 JSON 值。Call 按类型压平成数组/引用。"""
    if isinstance(v, Call):
        if v.name in ('Vector2', 'Rect2', 'Vector3', 'Color', 'PoolRealArray',
                      'PoolIntArray', 'PoolVector2Array', 'PoolStringArray'):
            return [plain(a) for a in v.args]
        if v.name == 'SubResource':
            return {'$sub': int(v.args[0])}
        if v.name == 'ExtResource':
            return {'$ext': int(v.args[0])}
        if v.name == 'NodePath':
            return plain(v.args[0])
        return {'call': v.name, 'args': [plain(a) for a in v.args]}
    if isinstance(v, list):
        return [plain(a) for a in v]
    if isinstance(v, dict):
        return {k: plain(x) for k, x in v.items()}
    return v


def godot_eval(s):
    return plain(parse_value(tokenize(s), 0)[0])


# ---------------------------------------------------------------- tscn 分块

def sections(text):
    out, header, body = [], None, []
    for line in text.splitlines():
        if line.startswith('[') and line.rstrip().endswith(']'):
            if header is not None:
                out.append((header, '\n'.join(body)))
            header, body = line.strip(), []
        else:
            body.append(line)
    if header is not None:
        out.append((header, '\n'.join(body)))
    return out


def logical_lines(body):
    """合并跨行的 key = value（花括号/方括号/圆括号配平）。"""
    out, buf, depth = [], '', 0
    for line in body.splitlines():
        if buf:
            buf += '\n' + line
        else:
            buf = line
        depth += line.count('(') + line.count('[') + line.count('{')
        depth -= line.count(')') + line.count(']') + line.count('}')
        if depth <= 0 and buf.strip():
            out.append(buf)
            buf, depth = '', 0
    if buf.strip():
        out.append(buf)
    return out


def kv(line):
    if '=' not in line:
        return None, None
    k, v = line.split('=', 1)
    return k.strip(), v.strip()


def header_attrs(h):
    return dict(re.findall(r'(\w+)\s*=\s*("[^"]*"|\S+)', h[1:-1]))


# ---------------------------------------------------------------- 单场景导出

def export_scene(filename, label):
    path = os.path.join(SCENES, filename)
    text = open(path, encoding='utf-8').read()
    secs = sections(text)

    ext, atlas, frames, anims, nodes = {}, {}, {}, {}, {}

    for header, body in secs:
        attrs = header_attrs(header)
        typ = attrs.get('type', '').strip('"')
        rid = attrs.get('id')
        lines = logical_lines(body)

        if header.startswith('[ext_resource'):
            if rid:
                ext[rid] = {
                    'path': attrs.get('path', '').strip('"'),
                    'type': typ,
                }
            continue

        if typ == 'AtlasTexture':
            d = dict(filter(None, (kv(l) for l in lines)))
            a = {'atlas': None, 'region': None}
            if 'atlas' in d:
                a['atlas'] = godot_eval(d['atlas'])
            if 'region' in d:
                a['region'] = godot_eval(d['region'])
            atlas[rid] = a
            continue

        if typ == 'SpriteFrames':
            d = dict(filter(None, (kv(l) for l in lines)))
            if 'animations' not in d:
                continue
            lst = godot_eval(d['animations'])
            res = {}
            for a in lst:
                if not isinstance(a, dict):
                    continue
                name = a.get('name')
                res[name] = {
                    'speed': a.get('speed', 0.0),
                    'loop': a.get('loop', False),
                    'frames': a.get('frames', []),
                }
            frames[rid] = res
            continue

        if typ == 'Animation':
            d = dict(filter(None, (kv(l) for l in lines)))
            name = godot_eval(d['resource_name']) if 'resource_name' in d else ('id_' + str(rid))
            tracks = {}
            for k, v in d.items():
                m = re.match(r'tracks/(\d+)/(type|path|keys|interp|update)', k)
                if m:
                    tracks.setdefault(int(m.group(1)), {})[m.group(2)] = v
            out_tracks = []
            for ti in sorted(tracks):
                t = tracks[ti]
                kd = godot_eval(t['keys']) if 'keys' in t else {}
                out_tracks.append({
                    'index': ti,
                    'type': godot_eval(t['type']) if 'type' in t else 'value',
                    'path': godot_eval(t['path']) if 'path' in t else '',
                    'update': godot_eval(t['update']) if 'update' in t else 0,
                    'times': kd.get('times', []) if isinstance(kd, dict) else [],
                    'values': kd.get('values', []) if isinstance(kd, dict) else [],
                })
            anims[name] = {
                'id': rid,
                'length': godot_eval(d['length']) if 'length' in d else None,
                'step': godot_eval(d['step']) if 'step' in d else None,
                'tracks': out_tracks,
            }
            continue

        if header.startswith('[node '):
            d = dict(filter(None, (kv(l) for l in lines)))
            nd = {'type': typ, 'parent': attrs.get('parent', '').strip('"')}
            for key in ('position', 'scale', 'offset', 'centered', 'animation',
                        'frame', 'visible', 'flip_h', 'z_index'):
                if key in d:
                    nd[key] = godot_eval(d[key])
            name = attrs.get('name', '').strip('"')
            if name:
                nodes[name] = nd
            continue

    # 把 SpriteFrames 的 SubResource 引用解析成 atlas 文件 + region
    for sfid, sf in frames.items():
        for aname, a in sf.items():
            resolved = []
            for f in a['frames']:
                if isinstance(f, dict) and '$sub' in f:
                    at = atlas.get(str(f['$sub']))
                    if at and isinstance(at.get('atlas'), dict) and '$ext' in at['atlas']:
                        eid = str(at['atlas']['$ext'])
                        resolved.append({
                            'file': ext.get(eid, {}).get('path', ''),
                            'region': at.get('region'),
                        })
                    else:
                        resolved.append({'sub': f['$sub']})
                else:
                    resolved.append({'raw': f})
            a['frames'] = resolved

    # 派生：每条攻击动画的判定盒 / 连击取消帧 / 剑光层 / 身体帧序列
    derived = {}
    for name, a in anims.items():
        info = {'length': a['length'], 'tracks': []}
        can_combo_at, saber_anim, body_frames = None, None, None
        for t in a['tracks']:
            p = t['path'] or ''
            item = {k: t[k] for k in ('index', 'type', 'path', 'times', 'values')}
            info['tracks'].append(item)
            if t['type'] == 'method':
                for v in t['values']:
                    if isinstance(v, dict) and str(v.get('method', '')).lower().find('can_combo') >= 0:
                        if t['times']:
                            can_combo_at = t['times'][0]
            if p.endswith('AnimatedSprite:animation') and t['values']:
                saber_anim = t['values'][0]
            if p.endswith('Sprite:frame') and t['values']:
                body_frames = t['values']
        if body_frames is not None:
            info['bodyFrames'] = body_frames
        if can_combo_at is not None:
            info['canComboAt'] = can_combo_at
        if saber_anim is not None:
            info['saberAnim'] = saber_anim
        derived[name] = info

    # 枪口：所有 Projectile_Spawn_Point:position 轨道，按动画名归集
    muzzle = {}
    for name, a in anims.items():
        for t in a['tracks']:
            if (t['path'] or '').endswith('Projectile_Spawn_Point:position'):
                muzzle[name] = {'times': t['times'], 'values': t['values']}

    result = {
        'source': 'Mega Man X Code Red (X6 baseline)',
        'character': label,
        'scene': filename,
        'extResources': ext,
        'spriteFrames': frames,
        'animations': derived,
        'muzzleTracks': muzzle,
        'nodes': {k: v for k, v in nodes.items()
                  if any(s in k for s in ('Spawn', 'Hitbox', 'Collision', 'Sprite', 'Muzzle'))},
        'stats': {
            'extResources': len(ext),
            'atlasTextures': len(atlas),
            'spriteFramesSets': len(frames),
            'animations': len(anims),
            'tracks': sum(len(a['tracks']) for a in anims.values()),
            'muzzleTracks': len(muzzle),
        },
    }
    out = os.path.join(OUT, 'x6_%s.json' % label.lower())
    with open(out, 'w', encoding='utf-8') as f:
        json.dump(result, f, ensure_ascii=False, indent=1)
    return out, result


# ---------------------------------------------------------------- .gd 常量

GD_PATTERNS = [
    r'^enum\s+state\b.*', r'^var\s+speed\b.*', r'^var\s+AirDashCount\b.*',
    r'^var\s+dash_boost\b.*', r'^onready var\s+DashSpeed\b.*',
    r'^var\s+charge_threshold\b.*', r'DashTimer\.start\([^)]*\)',
    r'dash_boost\s*=\s*\d+', r'^\s*var\s+dash_time\b.*',
    r'^\s*velocity\.x\s*=.*', r'^\s*x_velocity\s*=.*',
    r'^func\s+_dash_start\b.*', r'^func\s+jump_function\b.*',
    r'state\.(DASH_START|DASHING|DASH_SKID|AIRDASH|FALLING):',
]


def export_player_constants():
    p = os.path.join(REF, 'scripts', 'entity', 'Player', 'EntityPlayer.gd')
    lines = open(p, encoding='utf-8').read().splitlines()
    hits = []
    for i, line in enumerate(lines, 1):
        for pat in GD_PATTERNS:
            if re.search(pat, line):
                hits.append({'line': i, 'text': line.rstrip()})
                break
    out = os.path.join(OUT, 'x6_player.json')
    with open(out, 'w', encoding='utf-8') as f:
        json.dump({
            'source': 'scripts/entity/Player/EntityPlayer.gd (X6 baseline)',
            'note': '原文行 + 行号，供逐条转译与复核；不在此处重新解释语义。',
            'lines': hits,
        }, f, ensure_ascii=False, indent=1)
    return out, hits


def main():
    os.makedirs(OUT, exist_ok=True)
    for fn, label in [('EntityPlayer_X.tscn', 'X'), ('EntityPlayer_Zero.tscn', 'Zero')]:
        out, r = export_scene(fn, label)
        print('%-22s %s' % (label, out))
        print('   ', r['stats'])
        print('    anims:', ', '.join(sorted(r['animations'])[:14]), '...')
    out, hits = export_player_constants()
    print('%-22s %s (%d source lines)' % ('EntityPlayer.gd', out, len(hits)))


if __name__ == '__main__':
    main()
