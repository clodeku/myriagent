"""切換檢視的追蹤拆解（2026-12-05 使用者回報：在對話與儀表板之間切換有點慢）。

讀 perf-probe.mjs 以 MYRIAGENT_PERF_VIEWSWITCH=<回合> MYRIAGENT_PERF_VIEWSWITCH_TRACE=<檔案> 錄的追蹤（整段來回切換），
每一次 click 從事件開始到它之後第一格畫面送出（Commit 結束）為止，算渲染程序主執行緒上各階段的毫秒數（執行緒時間 tdur，
機器被其他程式佔滿時比牆上時間可靠），依方向（單數次是到儀表板、雙數次是回對話）列出各階段的中位數，
另列 click 處理器本身、處理器裡強制的樣式與版面、樣式重算的元素數。

用法：python -X utf8 view-switch.py <追蹤.json>...
"""
import collections
import json
import statistics
import sys

PHASES = ('UpdateLayoutTree', 'Layout', 'PrePaint', 'Paint', 'Layerize', 'Commit')


def analyse(f):
    ev = json.load(open(f, encoding='utf-8'))['traceEvents']
    names = {(e['pid'], e['tid']): e['args']['name'] for e in ev if e.get('ph') == 'M' and e.get('name') == 'thread_name'}
    main = [k for k, v in names.items() if v == 'CrRendererMain'][0]
    evs = sorted((e for e in ev if (e['pid'], e['tid']) == main and e.get('ph') == 'X'), key=lambda e: e['ts'])
    clicks = [e for e in evs if e['name'] == 'EventDispatch' and (e.get('args', {}).get('data', {}) or {}).get('type') == 'click']
    rows = {'dashboard': [], 'chat': []}
    for i, c in enumerate(clicks):
        start, click_end = c['ts'], c['ts'] + c['dur']
        commits = [e for e in evs if e['name'] == 'Commit' and e['ts'] >= click_end]
        end = commits[0]['ts'] + commits[0]['dur'] if commits else click_end
        inside = [e for e in evs if e['ts'] >= start and e['ts'] + e['dur'] <= end]
        r = collections.Counter()
        for name in PHASES:
            last_end = -1
            for e in inside:
                if e['name'] != name or e['ts'] < last_end:
                    continue
                last_end = e['ts'] + e['dur']
                r[name] += e.get('tdur', e['dur']) / 1000
        r['處理器'] = c.get('tdur', c['dur']) / 1000
        r['強制排版'] = sum(e.get('tdur', e['dur']) / 1000 for e in inside if e['ts'] + e['dur'] <= click_end and e['name'] in ('UpdateLayoutTree', 'Layout'))
        r['樣式元素'] = sum((e.get('args', {}).get('elementCount') or 0) for e in inside if e['name'] == 'UpdateLayoutTree')
        r['到送出'] = (end - start) / 1000
        rows['dashboard' if i % 2 == 0 else 'chat'].append(r)
    return rows


KEYS = ('到送出', '處理器', '強制排版') + PHASES + ('樣式元素',)
for f in sys.argv[1:]:
    rows = analyse(f)
    print(f.replace(chr(92), '/').split('/')[-1])
    for d in ('dashboard', 'chat'):
        rs = rows[d]
        if not rs:
            continue
        med = {k: statistics.median(r[k] for r in rs) for k in KEYS}
        print(f"  {'到儀表板' if d == 'dashboard' else '回對話'}（{len(rs)} 次的中位數）：" + '  '.join(f"{k.split('::')[-1]}={med[k]:.0f}" for k in KEYS))
