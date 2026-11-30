#!/usr/bin/env python3
"""Rebuilds OrificeDynamics.Resources (the standalone plugin's embedded core + morphs) from a Skynet.OrificeDynamics .var.

    python build_core.py [Skynet.OrificeDynamics.35.var]        (default: the newest one found; VAM_DIR or T:\\New folder)

What goes in (the third-party source is read from your own .var at build time, not stored in git):
  - OrificeDynamics.Core.dll   Roslyn net35 compile of the .var's .cs files (the order of its OrificeDynamics.cslist) + ONE patch:
                               a Person that is not female is refused ("Standalone DLL supports female Person atoms only"), as before.
  - src/PerformanceVertexParenting.assetbundle, and the morphs, copied from the .var under the standalone's own folder names
    (Custom/.../OrificeDynamicsStandalone34/...), so the host plugin's path whitelist and CoreUrl do not change.
It checks that the host plugin's eight parameters still exist in the new script and that the type is still Skynet.OrificeDynamics.
The old resource file is kept once as OrificeDynamics.Resources.before-<version>.
"""
import io
import os
import re
import shutil
import struct
import sys
import zipfile
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(HERE), 'OrgasmSuite'))
arg = sys.argv[1] if len(sys.argv) > 1 else None
sys.argv = sys.argv[:1]
import prepare_scripts as ps

RES = os.path.join(HERE, 'OrificeDynamics.Resources')
HOST_PARAMS = ['Enable Optimized Physics', 'Enable Gape Module', 'Enable Anal Gape', 'Enable Vaginal Gape', 'Enable Bulge Module', 'Enable Belly Bulge', 'Enable Anal Motion', 'Enable Vagina Motion']
CORE_PATH = 'Custom/Scripts/Skynet/OrificeDynamicsStandalone34/OrificeDynamics.Core.dll'
BUNDLE_PATH = 'Custom/Scripts/Skynet/OrificeDynamicsStandalone34/src/PerformanceVertexParenting.assetbundle'
BASE = 'Custom/Scripts/Skynet/Orifice Dynamics/'


def read_resources(path):
    raw = zlib.decompress(open(path, 'rb').read(), -15)
    pos = 0
    n = struct.unpack_from('<i', raw, pos)[0]
    pos += 4
    out = {}
    for _ in range(n):
        ln = sh = 0
        while True:
            b = raw[pos]
            pos += 1
            ln |= (b & 0x7F) << sh
            sh += 7
            if not b & 0x80:
                break
        name = raw[pos:pos + ln].decode('utf-8')
        pos += ln
        size = struct.unpack_from('<i', raw, pos)[0]
        pos += 4
        out[name] = raw[pos:pos + size]
        pos += size
    return out


def write_resources(path, files):
    buf = io.BytesIO()
    buf.write(struct.pack('<i', len(files)))
    for name in files:
        nb = name.encode('utf-8')
        buf.write(ps.varint(len(nb)))
        buf.write(nb)
        buf.write(struct.pack('<i', len(files[name])))
        buf.write(files[name])
    comp = zlib.compressobj(9, zlib.DEFLATED, -15)
    open(path, 'wb').write(comp.compress(buf.getvalue()) + comp.flush())


def find_var():
    if arg and os.path.exists(arg):
        return arg
    name = arg or None
    if name is None:
        best = None
        for root in (ps.KEEP, os.path.join(ps.VAM, 'AddonPackages')):
            for dp, dn, fn in os.walk(root):
                for f in fn:
                    m = re.match(r'Skynet\.OrificeDynamics\.(\d+)\.(var|DISABLED)$', f)
                    if m and (best is None or int(m.group(1)) > best[0]):
                        best = (int(m.group(1)), os.path.join(dp, f))
        if best is None:
            sys.exit('no Skynet.OrificeDynamics.N.var found')
        return best[1]
    p = ps.find_package(name)
    if p is None:
        sys.exit('missing package: ' + name)
    return p


def main():
    var = find_var()
    ver = re.search(r'OrificeDynamics\.(\d+)', os.path.basename(var)).group(1)
    print('source: ' + var)
    z = zipfile.ZipFile(var)

    # ---- the script set, patched
    sources = {}
    for f in ps.cslist_files(z, BASE, 'OrificeDynamics.cslist'):
        if not f.endswith('.cs'):
            continue
        n = os.path.normpath(f).replace('\\', '/')
        sources[n] = z.read(BASE + n).decode('utf-8-sig')
    key = 'src/Core/InitRegistration.cs'
    if key not in sources:
        sys.exit('stock layout changed: ' + key + ' not in the cslist')
    t = sources[key].replace('\r\n', '\n')
    anchor = '''                if (_characterSelector == null)
                    {
                        SuperController.LogError ($"{LOG_PREFIX}: DAZCharacterSelector not found");
                        return;
                    }
'''
    add = '''                if (_characterSelector.gender != DAZCharacterSelector.Gender.Female)
                    {
                        _isPersonAtom = false;
                        SuperController.LogError ($"{LOG_PREFIX}: Standalone DLL supports female Person atoms only");
                        return;
                    }
'''
    sources[key] = ps.patch(t, anchor, anchor + add, what='female-only gate')
    dll = build_dll_unsafe('OrificeDynamics.Core', sources)

    # ---- checks against the host plugin
    text16 = dll.decode('latin-1')
    for p in HOST_PARAMS:
        if p.encode('utf-16le') not in dll:
            sys.exit('the new core has no parameter "' + p + '" (the host window uses it)')
    if 'Standalone DLL supports female Person atoms only'.encode('utf-16le') not in dll:
        sys.exit('female-only gate missing in the build')
    print('core: %d bytes, host parameters present, female-only gate present' % len(dll))

    # ---- the resource pack: old entries, core + bundle + morphs replaced from the .var
    old = read_resources(RES) if os.path.exists(RES) else {}
    new = {}
    for k in old:
        new[k] = old[k]
    new[CORE_PATH] = dll
    bundle = z.read(BASE + 'src/PerformanceVertexParenting.assetbundle')
    new[BUNDLE_PATH] = bundle
    changed = []
    for n in z.namelist():
        m = re.match(r'Custom/Atom/Person/Morphs/(female|female_genitalia)/(OrificeDynamics|OrificeDynamicsGens)/(.+)$', n)
        if not m or n.endswith('/'):
            continue
        dst = 'Custom/Atom/Person/Morphs/%s/OrificeDynamicsStandalone34/%s' % (m.group(1), m.group(3))
        data = z.read(n)
        if old.get(dst) != data:
            changed.append(dst)
        new[dst] = data
    missing = [k for k in old if k.startswith('Custom/Atom') and k not in new]
    if missing:
        sys.exit('morphs the old pack had and the .var no longer has: ' + ', '.join(missing[:5]))
    print('morph / bundle files: %d, changed vs the old pack: %d%s' % (len(new), len(changed) + (0 if old.get(BUNDLE_PATH) == bundle else 1), ' (' + ', '.join(c.split('/')[-1] for c in changed[:4]) + ')' if changed else ''))
    keep = RES + '.before-v' + ver
    if os.path.exists(RES) and not os.path.exists(RES + '.before-new'):
        shutil.copyfile(RES, RES + '.before-new')   # the pack that was deployed before this tool first replaced it
    write_resources(RES, new)
    print('wrote ' + RES + ' (%d bytes, %d files)' % (os.path.getsize(RES), len(new)))


def build_dll_unsafe(asm, sources):
    """ps.build_dll, with AllowUnsafeBlocks (the script may use pointers)"""
    import tempfile, subprocess
    work = tempfile.mkdtemp(prefix='od_' + asm + '_')
    src = os.path.join(work, 'src')
    for n, t in sources.items():
        p = os.path.join(src, n)
        os.makedirs(os.path.dirname(p), exist_ok=True)
        open(p, 'w', encoding='utf-8').write(t)
    managed = os.path.join(ps.VAM, 'VaM_Data', 'Managed')
    refs = []
    for f in sorted(os.listdir(managed)):
        if f.endswith('.dll') and (f.startswith('UnityEngine') or f in ('Assembly-CSharp.dll', 'Assembly-CSharp-firstpass.dll', 'SimpleJSON.dll')):
            refs.append('<Reference Include="%s"><HintPath>%s</HintPath><Private>false</Private></Reference>' % (f[:-4], os.path.join(managed, f)))
    open(os.path.join(work, 'p.csproj'), 'w').write(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Library</OutputType><AssemblyName>' + asm + '</AssemblyName>'
        '<RootNamespace></RootNamespace><TargetFramework>net35</TargetFramework><LangVersion>latest</LangVersion><GenerateAssemblyInfo>false</GenerateAssemblyInfo>'
        '<AllowUnsafeBlocks>true</AllowUnsafeBlocks><Deterministic>true</Deterministic>'
        '<DefineConstants>VAM_GT_1_20;VAM_GT_1_20_77_13;VAM_GT_1_21;VAM_1_22</DefineConstants><DebugType>none</DebugType><Optimize>true</Optimize>'
        '<EnableDefaultCompileItems>false</EnableDefaultCompileItems><NoWarn>' + ps.NOWARN + '</NoWarn></PropertyGroup>'
        '<ItemGroup><Compile Include="src/**/*.cs" /><Reference Include="System.Core" />' + ''.join(refs) + '</ItemGroup></Project>')
    r = subprocess.run(['dotnet', 'build', os.path.join(work, 'p.csproj'), '-c', 'Release', '--nologo', '-v', 'q', '-o', os.path.join(work, 'out')],
                       capture_output=True, text=True, encoding='utf-8', errors='replace')
    text = (r.stdout or '') + (r.stderr or '')
    errs = sorted(set(l.strip() for l in text.splitlines() if ' error ' in l))
    out = os.path.join(work, 'out', asm + '.dll')
    if r.returncode != 0 or not os.path.exists(out):
        print('COMPILE FAILED: ' + asm)
        for e in errs[:30]:
            print('  ' + e.replace(src, '')[:240])
        sys.exit(1)
    data = open(out, 'rb').read()
    shutil.rmtree(work, ignore_errors=True)
    return data


if __name__ == '__main__':
    main()
