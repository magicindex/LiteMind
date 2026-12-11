python3 << 'PYEOF'
import json, base64

s = json.load(open('/vol1/@appdata/cyberzero.litemind/state.json'))

# 找 Z97-HD3 (c_52807bc6b9) 相关 assignment 对应的 project
# 先列出所有项目的 step 模板信息
print("=== PROJECT TEMPLATE SIZES ===")
for p in s.get('projects', []):
    steps = p.get('steps', [])
    with_tpl = [(i+1, st) for i, st in enumerate(steps) 
                if st.get('params', {}).get('template')]
    if with_tpl:
        print(f"\n项目: {p['name']} ({len(steps)} 节点, 其中 {len(with_tpl)} 个带模板)")
        for idx, st in with_tpl:
            params = st['params']
            w = params.get('templateW', 0)
            h = params.get('templateH', 0)
            tpl_bytes = len(base64.b64decode(params['template'])) if params.get('template') else 0
            px = w * h
            print(f"  [{idx}] {st['name']:20s}  {w:4d}x{h:4d}  ({px:5d}px, {tpl_bytes:6d}B)")

PYEOF