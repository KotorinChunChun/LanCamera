"""Prints a compact summary of a lancam lab report (lab-report.json)."""
import json, sys
r = json.load(open(sys.argv[1], encoding='utf-8'))
print('result:', r.get('result'), r.get('error') or '')
def short(o):
    keys = ('valid', 'invalidOrPlaceholder', 'newSourceFrames', 'repeats', 'skippedSourceFrames', 'tags', 'latencyMsP50', 'latencyMsP95', 'latencyMsMax')
    return {k: o[k] for k in ('outputFps', 'placeholderFrames', 'maxOutputGapMs') if k in o} | {'regions': [{k: x[k] for k in keys} for x in o.get('regions', [])]}
for k, v in r.items():
    if not isinstance(v, dict):
        continue
    print('==', k)
    for kk, vv in v.items():
        if isinstance(vv, dict) and 'regions' in vv:
            print(' ', kk, json.dumps(short(vv), ensure_ascii=False))
        elif kk in ('statusA', 'statusB'):
            print(' ', kk, 'Remote', json.dumps(vv.get('Remote'), ensure_ascii=False)[:600])
            print('   comp', json.dumps(vv.get('Composition'))[:400])
        else:
            print(' ', kk, json.dumps(vv, ensure_ascii=False)[:500])
