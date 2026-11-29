#!/usr/bin/env python3
"""Rebuilds ONLY the FluidBridge assembly and puts it into the existing build/OrgasmSuite.scripts.bin.

prepare_scripts.py recompiles every script from the user's .var files. When one of those packages has moved on (a newer
BodyLanguage Lite, a disabled AutoTremble) that full rebuild would change scripts that were not touched, or fail. This keeps
every other script byte for byte as it was in the last build, and replaces only ZeroT.OrgasmSuite.FluidBridge.dll with a fresh
compile of ZeroT.FluidBridge.27.var + the anchored patches in prepare_scripts.patch_fluidbridge.

    python rebuild_fluidbridge.py          (reads build/OrgasmSuite.scripts.bin, writes it back, refreshes build/dll + build/stage)

The previous bin is kept once as build/OrgasmSuite.scripts.bin.before-fluidbridge.
"""
import io
import os
import shutil
import struct
import sys
import zlib

sys.argv = sys.argv[:1]   # prepare_scripts reads argv[1] as the VaM folder
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import prepare_scripts as ps

BIN = os.path.join(ps.OUT, 'OrgasmSuite.scripts.bin')
SOFT = ps.SOFT_FLAG


def read_bin(path):
    raw = zlib.decompress(open(path, 'rb').read(), -15)
    pos = 0
    n = struct.unpack_from('<i', raw, pos)[0]
    pos += 4
    out = {}
    soft = set()
    for _ in range(n):
        ln = 0
        shift = 0
        while True:
            b = raw[pos]
            pos += 1
            ln |= (b & 0x7F) << shift
            shift += 7
            if not b & 0x80:
                break
        name = raw[pos:pos + ln].decode('utf-8')
        pos += ln
        size = struct.unpack_from('<i', raw, pos)[0]
        pos += 4
        is_soft = bool(size & SOFT)
        size &= ~SOFT
        out[name] = raw[pos:pos + size]
        pos += size
        if is_soft:
            soft.add(name)
    return out, soft


def main():
    if not os.path.exists(BIN):
        sys.exit('no ' + BIN + ' to start from - run prepare_scripts.py once')
    keep = BIN + '.before-fluidbridge'
    if not os.path.exists(keep):
        shutil.copyfile(BIN, keep)
    files, soft = read_bin(BIN)
    ps.files.clear()
    ps.files.update(files)
    ps.ifmissing.clear()
    ps.ifmissing.update(soft)

    asm = 'ZeroT.OrgasmSuite.FluidBridge'
    data = ps.build_dll(asm, ps.collect_sources('fluidbridge', 'Custom/Scripts/ZeroT/FluidBridge/', 'FluidBridge.cslist', {'FluidBridge.cs': ps.patch_fluidbridge}))
    ps.put(ps.ROOT + 'FluidBridge/' + asm + '.dll', data)
    print('  rebuilt %-36s %7d bytes (was %d)' % (asm, len(data), len(files.get(ps.ROOT + 'FluidBridge/' + asm + '.dll', b''))))

    # stage + dll folder + pack, the same as prepare_scripts.build()
    for d in (ps.STAGE, os.path.join(ps.OUT, 'dll')):
        if os.path.isdir(d):
            shutil.rmtree(d)
        os.makedirs(d)
    for p, d in ps.files.items():
        fp = os.path.join(ps.STAGE, p)
        os.makedirs(os.path.dirname(fp), exist_ok=True)
        open(fp, 'wb').write(d)
        if p.lower().endswith('.dll') and p.startswith(ps.ROOT):
            open(os.path.join(ps.OUT, 'dll', os.path.basename(p)), 'wb').write(d)
    buf = io.BytesIO()
    buf.write(struct.pack('<i', len(ps.files)))
    for p in sorted(ps.files):
        name = p.encode('utf-8')
        buf.write(ps.varint(len(name)))
        buf.write(name)
        buf.write(struct.pack('<i', len(ps.files[p]) | (SOFT if p in ps.ifmissing else 0)))
        buf.write(ps.files[p])
    comp = zlib.compressobj(9, zlib.DEFLATED, -15)
    packed = comp.compress(buf.getvalue()) + comp.flush()
    open(BIN, 'wb').write(packed)
    print('%d files, %.2f MB packed -> %s' % (len(ps.files), len(packed) / 1e6, BIN))


if __name__ == '__main__':
    main()
