// 實機資料副本（realcopy.ps1，或任何開了遠端偵錯埠的 app）裡要主執行緒每一格推進的動畫（2026-12-05）：
// 一、追蹤 blink.animations：合成器接不了的動畫（compositeFailed 的原因碼與不支援的屬性）對到元素；
// 二、正在跑、目標卻沒有版面的動畫（display: none 底下、藏起來的面板）——合成器接不了（原因碼 131072／32），
//     同一個元素一段接一段補間時主執行緒就一直每秒 60 格（電腦狀態面板藏起來的延遲走勢，2026-12-05）。
// 原因碼（Chromium 的 CompositorAnimations::FailureReason）：8192 不支援的屬性（border-color、stroke…）、131072 動畫沒有效果、32 目標的合成狀態不對。
// 用法：node realcopy-anims.mjs [埠 9555] [秒數 4]
import { chromium } from 'playwright';

const port = process.argv[2] || '9555';
const secs = Number(process.argv[3] || 4);
const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
let page = null;
for (const c of browser.contexts()) for (const p of c.pages()) if (p.url().includes('myriagent.local/index.html')) page = p;
if (!page) throw new Error('找不到 app 的頁面');
const cdp = await page.context().newCDPSession(page);

const events = [];
cdp.on('Tracing.dataCollected', (e) => events.push(...e.value));
const done = new Promise((resolve) => cdp.once('Tracing.tracingComplete', resolve));
await cdp.send('Tracing.start', { traceConfig: { includedCategories: ['blink.animations', 'devtools.timeline'] }, transferMode: 'ReportEvents' });
// 同時每 100 ms 看一次正在跑、目標沒有版面的動畫
const noLayout = await page.evaluate(async (ms) => {
  const out = {};
  const desc = (el) => {
    const cls = (x) => (typeof x.className === 'string' ? x.className : x.className?.baseVal || '').trim().split(/\s+/).filter(Boolean).slice(0, 2).join('.');
    const p = el.parentElement;
    return (p ? p.tagName.toLowerCase() + (cls(p) ? '.' + cls(p) : '') + ' > ' : '') + el.tagName.toLowerCase() + (cls(el) ? '.' + cls(el) : '');
  };
  const t0 = performance.now();
  while (performance.now() - t0 < ms) {
    for (const a of document.getAnimations()) {
      if (a.playState !== 'running' || !a.effect || !a.effect.target) continue;
      const el = a.effect.target;
      if (el.getClientRects().length) continue;
      const k = a.constructor.name + ' ' + (a.animationName || a.transitionProperty || '') + ' ' + desc(el) + (a.effect.pseudoElement || '')
        + (el.closest('[data-parked]') ? '（停放中）' : '');
      out[k] = (out[k] || 0) + 1;
    }
    await new Promise((r) => setTimeout(r, 100));
  }
  return out;
}, secs * 1000);
await cdp.send('Tracing.end');
await done;

const keyOf = (e) => e.id || (e.id2 && (e.id2.local || e.id2.global)) || '';
// 失敗的事件只帶 id，元素記在同一個 id 的開始事件上；id 是動畫物件的位址、會被重複使用，所以取失敗之前最近的那一個開始事件
const begins = new Map();
for (const e of events) if (e.name === 'Animation' && (e.ph === 'b' || e.ph === 'S') && e.args?.data) (begins.get(keyOf(e)) || begins.set(keyOf(e), []).get(keyOf(e))).push(e);
const beginOf = (e) => { let best = null; for (const b of begins.get(keyOf(e)) || []) if (b.ts <= e.ts && (!best || b.ts > best.ts)) best = b; return best ? best.args.data : {}; };
const fails = new Map();
for (const e of events) {
  const d = e.name === 'Animation' && e.args?.data;
  if (!d || !d.compositeFailed) continue;
  const b0 = beginOf(e);
  const k = JSON.stringify({ reason: d.compositeFailed, props: d.unsupportedProperties || [], node: d.nodeName || b0.nodeName || '（追蹤開始之前就在跑，對不到元素）', name: b0.name || b0.displayName || '' });
  fails.set(k, (fails.get(k) || 0) + 1);
}
console.log('合成器接不了的動畫（' + secs + ' 秒內的次數）：' + (fails.size ? '' : '沒有'));
for (const [k, v] of [...fails.entries()].sort((a, b) => b[1] - a[1])) console.log(String(v).padStart(5), k);
console.log('正在跑、目標沒有版面的動畫（每 100 ms 取樣的次數）：' + (Object.keys(noLayout).length ? '' : '沒有'));
for (const [k, v] of Object.entries(noLayout).sort((a, b) => b[1] - a[1])) console.log(String(v).padStart(5), k);
process.exit(0);
