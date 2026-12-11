python3 << 'PYEOF'
import json
s = json.load(open('/vol1/@appdata/cyberzero.litemind/state.json'))
targets = ['录制 12-10 09:25（5物料）', '录制 12-09 （4条）']
for p in s.get('projects', []):
    if p['name'] not in targets:
        continue
    steps = p.get('steps', [])
    print()
    print("="*110)
    print("项目:", p['name'], " id:", p.get('id'), " 节点数:", len(steps))
    print("="*110)
    for i, st in enumerate(steps):
        if st.get('type') != 'click':
            continue
        pa = st.get('params') or {}
        loc = st.get('locator') or {}
        win = loc.get('window') or {}
        off = loc.get('offset') or {}
        ab = loc.get('absolute') or {}
        fi = pa.get('findImage', '(default=true)')
        tpl = pa.get('template', '')
        print("[{:>2}] mode={} abs=({},{}) offset=({},{}) findImage={} tpl={}x{} tplBytes={}".format(
            i+1, loc.get('mode'), ab.get('x'), ab.get('y'), off.get('dx'), off.get('dy'),
            fi, pa.get('templateW',0), pa.get('templateH',0), len(tpl)))
        print("     window: process={} class={} title={}".format(
            win.get('process'), win.get('className'), win.get('titleRegex')))
PYEOF