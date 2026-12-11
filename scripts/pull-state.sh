python3 << 'PYEOF'
import json
s = json.load(open('/vol1/@appdata/cyberzero.litemind/state.json'))
print('=== ASSIGNMENTS ===')
for a in s.get('assignments', []):
    print('  {} | {:10s} | {} -> client={} (loop {}/{})'.format(
        a['id'], a['status'], a.get('projectName',''),
        a.get('clientName',''), a.get('currentLoop',0), a.get('loops',0)))
print()
print('=== CLIENTS ===')
for c in s.get('clients', []):
    print('  {:20s} | v{} | dpiScale={} | {} last={}'.format(
        c['name'], c['version'], c['screen']['dpiScale'], c['os'][:25], c['lastSeen'][:19]))
PYEOF