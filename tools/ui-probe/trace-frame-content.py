# 每一格主執行緒畫面的內容：這一格派送了哪些事件、跑了哪些 requestAnimationFrame 回呼、有沒有退回主執行緒的動畫，
# 合併成幾類，各列每秒幾格、花多少執行緒時間（tdur：排隊等處理器的時間不算）、幾成要重新圖層化（2026-12-23）。
# 用法：先收追蹤 node realcopy-live.mjs 9557 --rounds 1 --secs 4 --raw <檔> [--off item,header,…]，再 python -X utf8 trace-frame-content.py <檔>
# 「什麼都沒有」的格：沒有事件、沒有回呼、沒有主執行緒動畫——多半是會結束的動畫開始或結束（瀏覽器自己要的 1～3 格），
# 或要了又取消的影格（requestAnimationFrame 之後 cancelAnimationFrame，瀏覽器照樣畫那一格）
import bisect
import collections
import json
import sys

events = json.load(open(sys.argv[1], encoding='utf-8'))['traceEvents']
main = collections.Counter((e['pid'], e['tid']) for e in events if e['name'] == 'WebFrameWidgetImpl::UpdateLifecycle').most_common(1)[0][0]
m = sorted((e for e in events if (e['pid'], e['tid']) == main and 'ts' in e), key=lambda e: (e['ts'], -e.get('dur', 0)))
ts = [e['ts'] for e in m]
frames = [e for e in m if e['name'] == 'WebFrameWidgetImpl::BeginMainFrame' and e['ph'] == 'X']

# 合成器接不了（compositeFailed）的動畫，各自從什麼時候跑到什麼時候
open_, spans = {}, []
for e in sorted((e for e in events if e['name'] == 'Animation' and 'ts' in e), key=lambda e: e['ts']):
    key, data = e['id2']['local'], e['args'].get('data') or {}
    if e['ph'] == 'b':
        open_[key] = [e['ts'], data.get('name') or data.get('displayName') or 'waapi', 0]
    if data.get('compositeFailed') and key in open_:
        open_[key][2] = data['compositeFailed']
    if e['ph'] == 'e' and key in open_:
        s = open_.pop(key)
        spans.append((s[0], e['ts'], s[1], s[2]))
spans += [(s[0], 9e18, s[1], s[2]) for s in open_.values()]
on_main = [s for s in spans if s[3]]

groups = collections.defaultdict(lambda: [0, 0.0, 0.0, 0])
for i, f in enumerate(frames):
    until = frames[i + 1]['ts'] if i + 1 < len(frames) else f['ts'] + 3e5
    inside = m[bisect.bisect_left(ts, f['ts']):bisect.bisect_left(ts, until)]
    begin = [e for e in inside if e['ts'] < f['ts'] + f['dur']]
    kinds = {((e['args'] or {}).get('data') or {}).get('type') for e in begin if e['name'] == 'EventDispatch'}
    callbacks = set()
    for r in (e for e in begin if e['name'] == 'FireAnimationFrame'):
        for e in begin:
            if e['name'] == 'FunctionCall' and r['ts'] <= e['ts'] < r['ts'] + r.get('dur', 0):
                d = e['args'].get('data') or {}
                callbacks.add((d.get('functionName') or '?') + '@' + str(d.get('url', '')).split('/')[-1])
                break
    running = {s[2] for s in on_main if s[0] <= f['ts'] <= s[1]}
    name = ' + '.join(sorted(callbacks) + ['事件:' + str(k) for k in sorted(kinds, key=str)] + ['動畫:' + r for r in sorted(running)]) or '什麼都沒有'
    life = [e for e in inside if e['name'] == 'WebFrameWidgetImpl::UpdateLifecycle' and e['ph'] == 'X']
    layerize = [e for e in inside if e['name'] == 'PaintArtifactCompositor::Update' and e['ph'] == 'X']
    g = groups[name]
    g[0] += 1
    g[1] += f.get('tdur', 0) / 1000
    g[2] += sum(e.get('tdur', 0) for e in life) / 1000
    g[3] += len(layerize)

secs = (frames[-1]['ts'] - frames[0]['ts']) / 1e6
print(f'{len(frames) / secs:.1f} 格／秒')
print('格／秒  合計ms／秒  每格回呼ms  每格畫面ms  圖層化  內容')
for name, g in sorted(groups.items(), key=lambda x: -(x[1][1] + x[1][2])):
    print(f'{g[0] / secs:5.1f} {(g[1] + g[2]) / secs:9.1f} {g[1] / g[0]:10.1f} {g[2] / g[0]:10.1f} {g[3] / g[0]:9.2f}  {name[:200]}')
