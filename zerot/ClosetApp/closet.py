#!/usr/bin/env python
"""VaM Closet - a clothing-only browser for VaM in the style of Qvaro.

  * browse / search every clothing item and clothing preset VaM packages carry (read-only from Qvaro's catalog.sqlite)
  * "Add to VaM" puts the piece on the current female Person through the Qvaro Appearance Bridge plugin
  * "Worn" tab: what the current female Person wears right now (live), and a button per piece to take it off

Everything talks to VaM through small files in <VaM>\\Qvaro_Data (written / read by ZeroT.QvaroAppearanceBridge.dll):
  worn_clothing.json            bridge -> app   (rewritten when anything changes, heartbeat every 2 s)
  applyvam_queue\\<job>.json     app -> bridge   (put clothing on; same queue and format Qvaro uses)
  closet_queue\\<job>.json       app -> bridge   (take clothing off)
  applyvam_status_<job>.json    bridge -> app   (result of either)
"""
import io, json, os, re, sqlite3, subprocess, sys, threading, time, zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

PORT = 47831
HERE = getattr(sys, '_MEIPASS', os.path.dirname(os.path.abspath(__file__)))


def find_vam():
    env = os.environ.get('CLOSET_VAM')
    if env and os.path.isfile(os.path.join(env, 'VaM.exe')):
        return env
    exe_dir = os.path.dirname(os.path.abspath(sys.executable if getattr(sys, 'frozen', False) else __file__))
    for d in (exe_dir, os.path.dirname(exe_dir), r'T:\New folder'):
        if os.path.isfile(os.path.join(d, 'VaM.exe')):
            return d
    return r'T:\New folder'


VAM = find_vam()
QDATA = os.path.join(VAM, 'Qvaro_Data')
DATA = os.path.join(VAM, 'Closet_Data')
THUMBS = os.path.join(DATA, 'thumbs')
CATALOG = os.path.join(QDATA, 'catalog.sqlite')
os.makedirs(THUMBS, exist_ok=True)

TYPES = ('ClothingFemale', 'ClothingMale', 'ClothingPreset')
IMG_EXT = ('.jpg', '.png', '.jpeg')
_ver = re.compile(r'\.(\d+|latest)$', re.I)


def pkg_base(pid):
    return _ver.sub('', pid or '')


def pkg_version(pid):
    m = _ver.search(pid or '')
    return int(m.group(1)) if m and m.group(1).isdigit() else (10 ** 9 if m else 0)


# ------------------------------------------------------------------------------------------------ catalog
class Catalog:
    def __init__(self):
        self.lock = threading.Lock()
        self.items = []
        self.by_id = {}
        self.by_ref = {}
        self.by_pkg = {}
        self.stamp = None
        self.error = ''
        self.load()

    @staticmethod
    def _stamp():
        try:
            return tuple(os.stat(p).st_mtime_ns if os.path.exists(p) else 0 for p in (CATALOG, CATALOG + '-wal'))
        except OSError:
            return None

    def load(self):
        stamp = self._stamp()
        if stamp is None:
            self.error = 'Qvaro catalog not found: ' + CATALOG
            return
        try:
            db = sqlite3.connect('file:' + CATALOG.replace('\\', '/') + '?mode=ro', uri=True, timeout=10)
            q = ('select i.id,i.package_id,i.uid,i.type,i.title,i.tags,i.creator,i.path,i.size,i.mtime,'
                 'p.path,p.license,p.size,p.is_enabled,p.category from items i left join packages p on p.id=i.package_id '
                 'where i.type in (?,?,?)')
            rows = db.execute(q, TYPES).fetchall()
            db.close()
        except Exception as e:  # locked / being rewritten: keep the old data, try again later
            self.error = 'catalog: %s' % e
            return
        items, by_id, by_ref, by_pkg = [], {}, {}, {}
        for r in rows:
            it = dict(id=r[0], pkg=r[1] or '', uid=r[2] or '', type=r[3], title=r[4] or '', tags=r[5] or '', creator=r[6] or '',
                      path=r[7] or '', size=r[8] or 0, mtime=r[9] or 0, pkgPath=r[10] or '', license=r[11] or '', pkgSize=r[12] or 0,
                      enabled=bool(r[13]), category=r[14] or '')
            it['hay'] = ' '.join((it['title'], it['creator'], it['tags'], it['pkg'], it['uid'])).lower()
            it['name'] = it['title'].lower()
            items.append(it)
            by_id[it['id']] = it
            by_pkg.setdefault(it['pkg'], []).append(it)
            k = (pkg_base(it['pkg']).lower(), it['path'].lower())
            old = by_ref.get(k)
            if old is None or pkg_version(it['pkg']) > pkg_version(old['pkg']):
                by_ref[k] = it
        with self.lock:
            self.items, self.by_id, self.by_ref, self.by_pkg, self.stamp, self.error = items, by_id, by_ref, by_pkg, stamp, ''

    def watch(self):
        while True:
            time.sleep(5)
            if self._stamp() != self.stamp:
                self.load()

    def match_ref(self, ref):
        if not ref or ':/' not in ref:
            return None
        pkg, path = ref.split(':/', 1)
        return self.by_ref.get((pkg_base(pkg).lower(), path.replace('\\', '/').lower()))


CAT = Catalog()


# ------------------------------------------------------------------------------------------------ thumbnails
_thumb_gate = threading.Semaphore(6)


def thumb_for(it):
    out = os.path.join(THUMBS, it['id'] + '.jpg')
    none = out + '.none'
    if os.path.exists(out):
        return open(out, 'rb').read()
    if os.path.exists(none):
        return None
    pkg = os.path.join(VAM, it['pkgPath'].replace('/', os.sep)) if it['pkgPath'] else ''
    data = None
    with _thumb_gate:
        if pkg and os.path.isfile(pkg):
            try:
                base = it['path'][:-4] if '.' in os.path.basename(it['path']) else it['path']
                with zipfile.ZipFile(pkg) as z:
                    names = None
                    for ext in IMG_EXT:
                        cand = base + ext
                        try:
                            data = z.read(cand)
                            break
                        except KeyError:
                            if names is None:
                                names = {n.lower(): n for n in z.namelist()}
                            hit = names.get(cand.lower())
                            if hit:
                                data = z.read(hit)
                                break
            except Exception:
                data = None
    if data:
        try:
            from PIL import Image
            im = Image.open(io.BytesIO(data))
            im = im.convert('RGB')
            im.thumbnail((340, 340))
            buf = io.BytesIO()
            im.save(buf, 'JPEG', quality=84)
            data = buf.getvalue()
            with open(out, 'wb') as f:
                f.write(data)
            return data
        except Exception:
            pass
    try:
        open(none, 'wb').close()
    except OSError:
        pass
    return None


# ------------------------------------------------------------------------------------------------ talking to VaM
def read_json(path):
    try:
        with open(path, 'r', encoding='utf-8-sig') as f:
            return json.load(f)
    except (OSError, ValueError):
        return None


def drop(folder, name, obj):
    touch_alive()
    os.makedirs(folder, exist_ok=True)
    tmp = os.path.join(folder, name + '.tmp')
    with open(tmp, 'w', encoding='utf-8') as f:
        json.dump(obj, f)
    os.replace(tmp, os.path.join(folder, name + '.json'))


def kit_state():
    d = read_json(os.path.join(QDATA, 'clothing_kit_state.json')) or {}
    return {a.get('uid', ''): set(a.get('items', [])) for a in d.get('atoms', [])}


def fx_state():
    d = read_json(os.path.join(QDATA, 'clothing_fx_state.json')) or {}
    return {a.get('uid', ''): a for a in d.get('atoms', [])}


def fx_match(name, names):
    # the plugins list a piece as 'Dress' or 'Dress (2)'; accept an exact (case-insensitive) hit or a single numbered one
    low = name.lower()
    for n in names:
        if n.lower() == low:
            return n
    hits = [n for n in names if n.lower().startswith(low + ' (')]
    return hits[0] if len(hits) == 1 else None


def wrap_names(uid, name):
    # ClothingDissolve lists pieces as '<creator folder>:<file name>'
    p = uid.split(':/', 1)[-1].split('/')
    out = [name]
    if 'Clothing' in p:
        i = p.index('Clothing')
        if i + 2 < len(p) - 1:
            out.append(p[i + 2] + ':' + os.path.splitext(p[-1])[0])
    return out


_wcache = [None, None]


def worn_state():
    sig = []
    for n in ('worn_clothing.json', 'clothing_kit_state.json', 'clothing_fx_state.json'):
        try:
            sig.append(os.stat(os.path.join(QDATA, n)).st_mtime_ns)
        except OSError:
            sig.append(0)
    sig = tuple(sig)
    if _wcache[0] == sig and _wcache[1] is not None and time.time() - _wcache[1]['_t'] < 1.0:
        d = dict(_wcache[1]); d.pop('_t', None)
        return d
    d = _worn_state()
    _wcache[0] = sig
    _wcache[1] = dict(d, _t=time.time())
    return d


def _worn_state():
    kits = kit_state()
    fx = fx_state()
    d = read_json(os.path.join(QDATA, 'worn_clothing.json'))
    if not d:
        return {'alive': False, 'current': '', 'atoms': [], 'age': None}
    age = time.time() - float(d.get('time', 0) or 0)
    atoms = []
    for a in d.get('atoms', []):
        items = []
        f = fx.get(a.get('uid', ''), {})
        dis, rip = f.get('dissolve', {}) or {}, f.get('ripper', {}) or {}
        dvals = {i.get('name', ''): float(i.get('value', 0) or 0) for i in dis.get('items', [])}
        rnames = list(rip.get('items', []))
        for w in a.get('items', []):
            dn = None
            for cand in wrap_names(w.get('uid', ''), w.get('name', '')):
                dn = fx_match(cand, list(dvals))
                if dn:
                    break
            rn = fx_match(w.get('name', ''), rnames)
            kit = w.get('uid', '') in kits.get(a.get('uid', ''), set())
            m = CAT.match_ref(w.get('ref', ''))
            items.append({'uid': w.get('uid', ''), 'name': w.get('name', '') or w.get('uid', ''), 'creator': w.get('creator', ''),
                          'ref': w.get('ref', ''), 'tags': w.get('tags', ''), 'id': m['id'] if m else '', 'locked': str(w.get('locked', False)).lower() == 'true', 'kit': kit, 'dv': dvals.get(dn, 0.0) if dn else 0.0, 'rippable': rn is not None,
                          'license': m['license'] if m else ''})
        items.sort(key=lambda x: x['name'].lower())
        atoms.append({'uid': a.get('uid', ''), 'items': items,
                      'fx': {'dissolve': str(dis.get('present', False)).lower() == 'true', 'dv': float(dis.get('value', 0) or 0),
                             'ripper': str(rip.get('present', False)).lower() == 'true', 'seen': bool(f)}})
    return {'alive': age < 6, 'current': d.get('current', ''), 'atoms': atoms, 'age': round(age, 1)}


def new_job(prefix):
    return '%s%d' % (prefix, int(time.time() * 1000))


def api_add(body):
    ids = [i for i in body.get('ids', []) if i in CAT.by_id]
    if not ids:
        return {'ok': False, 'error': 'no such item'}, 400
    chosen = [CAT.by_id[i] for i in ids]
    items, pkgs, seen = [], [], set()
    for it in chosen:
        items.append({'ref': '%s:/%s' % (it['pkg'], it['path']), 'uid': it['uid']})
        if it['pkg'] not in seen:
            seen.add(it['pkg'])
            pkgs.append({'uid': it['pkg'], 'path': it['pkgPath']})
    job = new_job('c')
    req = {'job': job, 'kind': 'clothing', 'ref': items[0]['ref'], 'uid': items[0]['uid'],
           'title': chosen[0]['title'] if len(chosen) == 1 else '%d clothing items' % len(chosen), 'packages': pkgs}
    if len(items) > 1:
        req['items'] = items
    if body.get('atom'):
        req['atom'] = body['atom']
    drop(os.path.join(QDATA, 'applyvam_queue'), job, req)
    return {'ok': True, 'job': job}, 200


def api_lock(body):
    job = new_job('k')
    req = {'job': job, 'kind': 'lock', 'locked': bool(body.get('locked'))}
    if body.get('atom'):
        req['atom'] = body['atom']
    if body.get('all'):
        req['all'] = True
    else:
        req['items'] = [{'uid': i.get('uid', '')} for i in body.get('items', [])]
        if not req['items']:
            return {'ok': False, 'error': 'nothing selected'}, 400
    drop(os.path.join(QDATA, 'closet_queue'), job, req)
    return {'ok': True, 'job': job}, 200


def api_kit(body):
    job = new_job('s')
    items = [{'uid': i.get('uid', '')} for i in body.get('items', []) if i.get('uid')]
    if not items:
        return {'ok': False, 'error': 'nothing selected'}, 400
    drop(os.path.join(QDATA, 'kit_queue'), job, {'job': job, 'atom': body.get('atom', ''), 'items': items})
    return {'ok': True, 'job': job}, 200


def api_fx(body):
    action = body.get('action', '')
    if action not in ('dissolve', 'rip', 'restore', 'ensure'):
        return {'ok': False, 'error': 'unknown action'}, 400
    req = {'action': action, 'atom': body.get('atom', '')}
    if action == 'dissolve':
        try:
            req['value'] = max(0.0, min(1.0, float(body.get('value', 0))))
        except (TypeError, ValueError):
            return {'ok': False, 'error': 'bad value'}, 400
    if body.get('item'):
        req['item'] = str(body['item'])
    if body.get('items'):
        req['items'] = [str(i) for i in body['items'] if i]
    if action == 'rip' and not req.get('item') and not req.get('items'):
        return {'ok': False, 'error': 'nothing selected'}, 400
    if body.get('which'):
        req['which'] = str(body['which'])
    job = new_job('f')
    req['job'] = job
    drop(os.path.join(QDATA, 'fx_queue'), job, req)
    # tidy up the finished status files of earlier effect requests
    try:
        for n in os.listdir(QDATA):
            if n.startswith('applyvam_status_f') and time.time() - os.path.getmtime(os.path.join(QDATA, n)) > 600:
                os.remove(os.path.join(QDATA, n))
    except OSError:
        pass
    return {'ok': True, 'job': job}, 200


def api_unequip(body):
    job = new_job('u')
    req = {'job': job, 'kind': 'unequip'}
    if body.get('atom'):
        req['atom'] = body['atom']
    if body.get('all'):
        req['all'] = True
    else:
        req['items'] = [{'uid': i.get('uid', ''), 'ref': i.get('ref', '')} for i in body.get('items', [])]
        if not req['items']:
            return {'ok': False, 'error': 'nothing selected'}, 400
    drop(os.path.join(QDATA, 'closet_queue'), job, req)
    return {'ok': True, 'job': job}, 200


def public(it, worn_uids):
    return {'id': it['id'], 'uid': it['uid'], 'type': it['type'], 'title': it['title'], 'tags': it['tags'], 'creator': it['creator'],
            'pkg': it['pkg'], 'license': it['license'], 'enabled': it['enabled'], 'mtime': it['mtime'], 'size': it['pkgSize'],
            'worn': it['uid'] in worn_uids, 'locked': bool(worn_uids.get(it['uid'], False)) if it['type'] != 'ClothingPreset' else False}


def current_worn_uids():
    s = worn_state()
    cur = s['current']
    for a in s['atoms']:
        if a['uid'] == cur:
            return {w['uid']: w.get('locked', False) for w in a['items']}
    return {}


def api_items(q):
    tab = q.get('tab', ['items'])[0]
    gender = q.get('gender', ['Female'])[0]
    text = q.get('q', [''])[0].lower().split()
    sort = q.get('sort', ['name'])[0]
    desc = q.get('desc', ['0'])[0] == '1'
    enabled_only = q.get('enabled', ['0'])[0] == '1'
    worn_only = q.get('worn', ['0'])[0] == '1'
    offset = int(q.get('offset', ['0'])[0])
    limit = min(600, int(q.get('limit', ['240'])[0]))
    want = ('ClothingPreset',) if tab == 'presets' else (('ClothingMale',) if gender == 'Male' else ('ClothingFemale',))
    with CAT.lock:
        items = CAT.items
    worn = current_worn_uids()
    sel = [it for it in items if it['type'] in want and (not enabled_only or it['enabled'])
           and all(t in it['hay'] for t in text) and (not worn_only or it['uid'] in worn)]
    keys = {'name': lambda i: i['name'], 'date': lambda i: i['mtime'], 'creator': lambda i: (i['creator'].lower(), i['name']),
            'size': lambda i: i['pkgSize']}
    sel.sort(key=keys.get(sort, keys['name']), reverse=desc)
    return {'total': len(sel), 'items': [public(i, worn) for i in sel[offset:offset + limit]], 'error': CAT.error}


def api_item(q):
    it = CAT.by_id.get(q.get('id', [''])[0])
    if not it:
        return {'error': 'unknown item'}, 404
    d = public(it, current_worn_uids())
    d['path'] = it['path']
    d['pkgPath'] = it['pkgPath']
    d['category'] = it['category']
    d['others'] = [{'id': o['id'], 'title': o['title'], 'type': o['type']} for o in CAT.by_pkg.get(it['pkg'], []) if o['id'] != it['id']][:200]
    try:
        db = sqlite3.connect('file:' + CATALOG.replace('\\', '/') + '?mode=ro', uri=True, timeout=5)
        r = db.execute('select description,credits,dependencies,missing_dependencies from packages where id=?', (it['pkg'],)).fetchone()
        db.close()
        if r:
            d['description'], d['credits'], d['deps'], d['missing'] = r
    except Exception:
        pass
    return d, 200


# ------------------------------------------------------------------------------------------------ http
class Handler(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    last_ping = [0.0]

    def log_message(self, *a):
        pass

    def _send(self, code, body, ctype='application/json', extra=None):
        if isinstance(body, (dict, list)):
            body = json.dumps(body).encode('utf-8')
        elif isinstance(body, str):
            body = body.encode('utf-8')
        self.send_response(code)
        self.send_header('Content-Type', ctype)
        self.send_header('Content-Length', str(len(body)))
        self.send_header('Cache-Control', 'no-store')
        for k, v in (extra or {}).items():
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        u = urlparse(self.path)
        q = parse_qs(u.query)
        try:
            if u.path == '/':
                with open(os.path.join(HERE, 'ui.html'), 'rb') as f:
                    return self._send(200, f.read(), 'text/html; charset=utf-8')
            if u.path == '/api/ping':
                Handler.last_ping[0] = time.time()
                return self._send(200, {'ok': True})
            if u.path == '/api/config':
                return self._send(200, {'vam': VAM, 'count': len(CAT.items), 'error': CAT.error})
            if u.path == '/api/items':
                return self._send(200, api_items(q))
            if u.path == '/api/item':
                d, c = api_item(q)
                return self._send(c, d)
            if u.path == '/api/worn':
                touch_alive()
                return self._send(200, worn_state())
            if u.path == '/api/job':
                job = re.sub(r'[^A-Za-z0-9_-]', '', q.get('job', [''])[0])
                d = read_json(os.path.join(QDATA, 'applyvam_status_%s.json' % job))
                return self._send(200, d or {'job': job, 'state': 'waiting', 'message': 'waiting for VaM'})
            if u.path == '/thumb':
                it = CAT.by_id.get(q.get('id', [''])[0])
                data = thumb_for(it) if it else None
                if not data:
                    return self._send(404, b'', 'image/jpeg')
                return self._send(200, data, 'image/jpeg', {'Cache-Control': 'max-age=86400'})
            self._send(404, {'error': 'not found'})
        except (BrokenPipeError, ConnectionResetError):
            pass
        except Exception as e:
            try:
                self._send(500, {'error': str(e)})
            except Exception:
                pass

    def do_POST(self):
        try:
            n = int(self.headers.get('Content-Length', '0') or 0)
            body = json.loads(self.rfile.read(n) or b'{}')
            if self.path == '/api/add':
                d, c = api_add(body)
            elif self.path == '/api/kit':
                d, c = api_kit(body)
            elif self.path == '/api/fx':
                d, c = api_fx(body)
            elif self.path == '/api/lock':
                d, c = api_lock(body)
            elif self.path == '/api/unequip':
                d, c = api_unequip(body)
            else:
                d, c = {'error': 'not found'}, 404
            self._send(c, d)
        except (BrokenPipeError, ConnectionResetError):
            pass
        except Exception as e:
            try:
                self._send(500, {'error': str(e)})
            except Exception:
                pass


def find_browser():
    for p in (r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe', r'C:\Program Files\Microsoft\Edge\Application\msedge.exe',
              r'C:\Program Files\Google\Chrome\Application\chrome.exe', r'C:\Program Files (x86)\Google\Chrome\Application\chrome.exe'):
        if os.path.isfile(p):
            return p
    return None


def window(url):
    b = find_browser()
    if not b:
        import webbrowser
        webbrowser.open(url)
        return None
    return subprocess.Popen([b, '--app=' + url, '--user-data-dir=' + os.path.join(DATA, 'window'), '--window-size=1560,900',
                             '--no-first-run', '--disable-features=Translate'])


def go_easy():
    """Keep the app out of the game's way: below-normal priority (child WebView2 processes inherit it) and no GPU for the page."""
    try:
        import ctypes
        ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x00004000)  # BELOW_NORMAL_PRIORITY_CLASS
    except Exception:
        pass
    os.environ.setdefault('WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS', '--disable-gpu --disable-gpu-compositing --disable-features=Translate')


_alive = [0.0]


def touch_alive():
    """The game plugins only do Closet work while this file is fresh (the window is open and visible)."""
    now = time.time()
    if now - _alive[0] < 1.0:
        return
    _alive[0] = now
    try:
        os.makedirs(QDATA, exist_ok=True)
        with open(os.path.join(QDATA, 'closet_alive.txt'), 'w') as f:
            f.write(str(int(now)))
    except OSError:
        pass


def native_window(url):
    """Own window (WebView2) instead of an Edge --app window, so it has its own taskbar identity. Returns False if that is not possible."""
    try:
        import ctypes
        try:
            ctypes.windll.shell32.SetCurrentProcessExplicitAppUserModelID('ZeroT.VaMCloset')
        except Exception:
            pass
        import webview
        webview.create_window('VaM Closet', url, width=1560, height=900, min_size=(900, 560), background_color='#17171a')
        icon = os.path.join(HERE, 'closet.ico')
        webview.start(icon=icon if os.path.isfile(icon) else None, storage_path=os.path.join(DATA, 'webview'))
        return True
    except Exception:
        return False


def main():
    go_easy()
    url = 'http://127.0.0.1:%d/' % PORT
    try:
        srv = ThreadingHTTPServer(('127.0.0.1', PORT), Handler)
    except OSError:  # already running: just open another window on it
        if not native_window(url):
            window(url)
        return
    srv.daemon_threads = True
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    threading.Thread(target=CAT.watch, daemon=True).start()
    Handler.last_ping[0] = time.time()
    if native_window(url):  # returns when the window is closed
        srv.shutdown()
        return
    window(url)
    # fallback: leave when the browser window is gone (no ping for a while)
    while True:
        time.sleep(2)
        if time.time() - Handler.last_ping[0] > 45:
            break
    srv.shutdown()


if __name__ == '__main__':
    if len(sys.argv) > 1 and sys.argv[1] == '--selftest':
        print(json.dumps({'vam': VAM, 'items': len(CAT.items), 'err': CAT.error}))
        sys.exit(0)
    main()
