python3 << 'PYEOF'
import json
s = json.load(open('/vol1/@appdata/cyberzero.litemind/state.json'))
print("=== PROJECTS / CLOSE-BUTTON CLICK STEPS ===")
for p in s.get('projects', []):
    steps = p.get('steps', [])
    clicks = []
    for i, st in enumerate(steps):
        if st.get('type') != 'click':
            continue
        pa = st.get('params') or {}
        anchor = pa.get('anchor')
        tpl_w = pa.get('templateW', 0)
        tpl_h = pa.get('templateH', 0)
        fi = pa.get('findImage')
        ro = pa.get('rightOffset')
        to = pa.get('topOffset')
        loc = st.get('locator') or {}
        win = loc.get('window') or {}
        off = loc.get('offset') or {}
        ab = loc.get('absolute') or {}
        # 只关心窗口右上角附近的点击
        if anchor == 'top-right' or (ro is not None and ro >= 0 and ro <= 96):
            clicks.append((i+1, tpl_w, tpl_h, anchor, fi, ro, to,
                            off.get('dx'), off.get('dy'),
                            ab.get('x'), ab.get('y'),
                            win.get('process'), win.get('className'), win.get('titleRegex')))
    if clicks:
        print()
        print("项目: {}  ({} 节点)".format(p['name'], len(steps)))
        print("  序号  模板     anchor      findImage  rightOff topOff  offset(dx,dy)   abs(x,y)        process/class/title")
        for c in clicks:
            print("  [{:>2}] {:>3}x{:<3} {:>9} {:>9} {:>8} {:>6}  ({:>5},{:>4})   ({:>4},{:>4})   {} / {} / {}".format(
                c[0], c[1], c[2], str(c[3]), str(c[4]), str(c[5]), str(c[6]),
                str(c[7]), str(c[8]), str(c[9]), str(c[10]), c[11], c[12], c[13]))

print()
print("=== 全部项目模板尺寸统计 ===")
for p in s.get('projects', []):
    sizes = {}
    for st in p.get('steps', []):
        pa = st.get('params') or {}
        w = pa.get('templateW', 0); h = pa.get('templateH', 0)
        if w and h:
            k = "{}x{}".format(w, h)
            sizes[k] = sizes.get(k, 0) + 1
    print("  {:32s} {}".format(p['name'][:32], sizes))
PYEOF