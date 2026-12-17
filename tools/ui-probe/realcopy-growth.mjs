// 實機資料副本（realcopy.ps1）：開了很久的 app，對話欄累積的項目會不會讓網頁變慢（2026-12-17）。
// 對話欄以前不會把舊的項目移出網頁：開了很久的 app，執行中的大對話一個分頁就多了上千項。這支先量剛啟動的副本，
// 再把指定對話的項目往前載到目標數量（按「載入較早的訊息」，宿主一次 80 項），量同樣的東西，比較兩次。
// 用法：node realcopy-growth.mjs <埠> snapshot
//       node realcopy-growth.mjs <埠> measure [回合 5] [秒數 5]
//       node realcopy-growth.mjs <埠> inflate <對話 id 前 8 碼>=<項目數> …
// measure 每回合：主執行緒的 TaskDuration／ScriptDuration／樣式／版面（CDP Performance.getMetrics，threadTicks）、
// 影格（PrePaint）與 GC（MinorGC／MajorGC／V8.GC*）在主執行緒上的時間（tracing）、渲染與 GPU 程序的 CPU；取中位數。
import { chromium } from 'playwright';
import { phases } from './realcopy-trace.mjs';

const [port = '9561', mode = 'snapshot', ...rest] = process.argv.slice(2);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
let page = null;
for (const c of browser.contexts()) for (const p of c.pages()) if (p.url().includes('myriagent.local/index.html')) page = p;
if (!page) throw new Error('找不到 app 的頁面');
const bcdp = await browser.newBrowserCDPSession();
const cdp = await page.context().newCDPSession(page);
await cdp.send('Performance.enable', { timeDomain: 'threadTicks' });
// 副本的視窗放在螢幕外（不蓋住使用者的 app），WebView2 的像素比會變成 1；照大螢幕的視窗（CSS 3072×1656、125%）覆寫，只在這個連線期間有效
// 可用 MYRIAGENT_GROWTH_VIEWPORT=寬x高@比例 換
{
  const m = /^(\d+)x(\d+)@([\d.]+)$/.exec(process.env.MYRIAGENT_GROWTH_VIEWPORT || '3072x1656@1.25');
  if (m) {
    await cdp.send('Emulation.setDeviceMetricsOverride', { width: +m[1], height: +m[2], deviceScaleFactor: +m[3], mobile: false });
    await sleep(3000);
  }
}
const metric = (m, k) => (m.metrics.find((x) => x.name === k) || { value: 0 }).value;

async function snapshot() {
  const dom = await page.evaluate(() => {
    const views = [...document.querySelectorAll('section.conv[data-conv]')].map((s) => {
      const items = s.querySelector('.items');
      const shown = !s.hidden && s.offsetParent !== null;
      return { id: s.dataset.conv.slice(0, 8), shown, items: items ? items.children.length : 0, far: items ? items.querySelectorAll(':scope > .it-far').length : 0, nodes: s.getElementsByTagName('*').length };
    });
    return { w: innerWidth, h: innerHeight, dpr: devicePixelRatio, hidden: document.hidden, all: document.getElementsByTagName('*').length, views };
  });
  const m = await cdp.send('Performance.getMetrics');
  const big = dom.views.filter((v) => v.items >= 150 || v.shown).sort((a, b) => b.items - a.items);
  return {
    viewport: dom.w + 'x' + dom.h + '@' + dom.dpr, hidden: dom.hidden, elements: dom.all, views: dom.views.length,
    items: dom.views.reduce((s, v) => s + v.items, 0), shownItems: dom.views.filter((v) => v.shown).reduce((s, v) => s + v.items, 0),
    nodes: metric(m, 'Nodes'), listeners: metric(m, 'JSEventListeners'), heapMB: Math.round(metric(m, 'JSHeapUsedSize') / 1048576), heapTotalMB: Math.round(metric(m, 'JSHeapTotalSize') / 1048576),
    big: big.slice(0, 20).map((v) => `${v.id}${v.shown ? '*' : ''}:${v.items}/${v.far}far/${v.nodes}el`).join(' '),
  };
}

async function procs() {
  const { processInfo } = await bcdp.send('SystemInfo.getProcessInfo');
  const s = { renderer: 0, gpu: 0 };
  for (const p of processInfo) {
    const t = String(p.type).toLowerCase();
    if (t === 'renderer') s.renderer += p.cpuTime;
    if (t === 'gpu') s.gpu += p.cpuTime;
  }
  return s;
}

async function traceRound(secs) {
  const events = [];
  cdp.on('Tracing.dataCollected', (d) => events.push(...d.value));
  const done = new Promise((r) => cdp.once('Tracing.tracingComplete', r));
  await cdp.send('Tracing.start', { transferMode: 'ReportEvents', traceConfig: { includedCategories: ['devtools.timeline', 'v8', 'disabled-by-default-devtools.timeline', 'blink.user_timing'], excludedCategories: ['*'] } });
  await sleep(secs * 1000);
  await cdp.send('Tracing.end');
  await done;
  cdp.removeAllListeners('Tracing.dataCollected');
  // 主執行緒：CrRendererMain（同一個程序只看這一頁的那一條）
  const names = new Map();
  for (const e of events) if (e.name === 'thread_name' && e.args && e.args.name === 'CrRendererMain') names.set(e.pid + ':' + e.tid, true);
  let frames = 0, gc = 0, gcMajor = 0, longTasks = 0, longest = 0;
  const stack = new Map();
  for (const e of events) {
    const key = e.pid + ':' + e.tid;
    if (!names.has(key)) continue;
    if (e.name === 'PrePaint' && e.ph === 'X') frames++;
    if (e.name === 'RunTask' && e.ph === 'X' && e.dur > 50000) { longTasks++; longest = Math.max(longest, e.dur / 1000); }
    const isGc = e.name === 'MinorGC' || e.name === 'MajorGC' || e.name === 'V8.GCScavenger' || e.name === 'V8.GCFinalizeMC' || e.name === 'V8.GCIncrementalMarking' || e.name === 'BlinkGC.AtomicPhase' || e.name === 'V8.GC_MC_INCREMENTAL' || e.name === 'V8.GC_SCAVENGER';
    if (!isGc) continue;
    if (e.ph === 'X') { gc += e.dur / 1000; if (e.name === 'MajorGC' || e.name.includes('MC') || e.name.includes('Mark')) gcMajor += e.dur / 1000; }
    else if (e.ph === 'B') stack.set(key + e.name, e.ts);
    else if (e.ph === 'E' && stack.has(key + e.name)) { const d = (e.ts - stack.get(key + e.name)) / 1000; gc += d; if (e.name === 'MajorGC') gcMajor += d; stack.delete(key + e.name); }
  }
  return { frames: frames / secs, gcMs: gc / secs, gcMajorMs: gcMajor / secs, longTasks, longest: Math.round(longest) };
}

async function measure(rounds, secs) {
  const rows = [];
  for (let i = 0; i < rounds; i++) {
    const m0 = await cdp.send('Performance.getMetrics'); const p0 = await procs(); const t0 = Date.now();
    await sleep(secs * 1000);
    const m1 = await cdp.send('Performance.getMetrics'); const p1 = await procs(); const dt = (Date.now() - t0) / 1000;
    const d = (k) => (metric(m1, k) - metric(m0, k)) / dt * 1000;
    const tr = await traceRound(secs);
    rows.push({ task: d('TaskDuration'), script: d('ScriptDuration'), style: d('RecalcStyleDuration'), layout: d('LayoutDuration'), renderer: (p1.renderer - p0.renderer) / dt * 1000, gpu: (p1.gpu - p0.gpu) / dt * 1000, ...tr });
  }
  const med = (k) => { const v = rows.map((r) => r[k]).sort((a, b) => a - b); return Math.round(v[Math.floor(v.length / 2)] * 10) / 10; };
  const keys = Object.keys(rows[0]);
  return Object.fromEntries(keys.map((k) => [k, med(k)]));
}

async function inflate(targets) {
  // targets: { 前 8 碼: 項目數 }；每個檢視一直按「載入較早的訊息」到夠或沒有更早的
  for (let pass = 0; pass < 400; pass++) {
    const st = await page.evaluate((targets) => {
      const out = [];
      for (const s of document.querySelectorAll('section.conv[data-conv]')) {
        const id = s.dataset.conv.slice(0, 8);
        if (!(id in targets)) continue;
        const items = s.querySelector('.items');
        const n = items ? items.children.length : 0;
        const btn = s.querySelector('.older-btn');
        const row = s.querySelector('.older');
        const can = btn && row && !row.hidden && !btn.disabled;
        if (n < targets[id] && can) btn.click();
        out.push({ id, n, want: targets[id], can: !!can, busy: !!(btn && btn.disabled) });
      }
      return out;
    }, targets);
    const pending = st.filter((x) => x.n < x.want && (x.can || x.busy));
    if (!pending.length) return st;
    await sleep(350);
  }
  return null;
}

async function profile(secs) {
  // V8 CPU 剖析：自身耗時最多的函式（檔名:行）與 (garbage collector)／(program)（Blink 的樣式、排版、繪製算在 program）
  await cdp.send('Profiler.enable');
  await cdp.send('Profiler.setSamplingInterval', { interval: 200 });
  await cdp.send('Profiler.start');
  await sleep(secs * 1000);
  const { profile: p } = await cdp.send('Profiler.stop');
  const self = new Map();
  const dt = new Map();
  for (let i = 0; i < p.samples.length; i++) dt.set(p.samples[i], (dt.get(p.samples[i]) || 0) + (p.timeDeltas[i + 1] || 0));
  let total = 0;
  for (const n of p.nodes) {
    const t = (dt.get(n.id) || 0) / 1000;
    total += t;
    const cf = n.callFrame;
    const key = cf.url ? `${cf.functionName || '(anon)'} ${cf.url.split('/').pop()}:${cf.lineNumber + 1}` : cf.functionName || '?';
    self.set(key, (self.get(key) || 0) + t);
  }
  const rows = [...self].sort((a, b) => b[1] - a[1]).slice(0, 30);
  console.log(`profile ${secs}s, sampled ${Math.round(total)} ms`);
  for (const [k, t] of rows) console.log(`${(t / secs).toFixed(1).padStart(8)} ms/s  ${k}`);
}


if (mode === 'snapshot') console.log(JSON.stringify(await snapshot(), null, 1));
else if (mode === 'phases') await phases(cdp, Number(rest[0] || 4), rest.includes('--inv'));
else if (mode === 'profile') await profile(Number(rest[0] || 8));
else if (mode === 'reload') { await page.reload(); await sleep(Number(rest[0] || 60) * 1000); console.log(JSON.stringify(await snapshot(), null, 1)); }
else if (mode === 'measure') {
  const rounds = Number(rest[0] || 5), secs = Number(rest[1] || 5);
  console.log(JSON.stringify(await snapshot()));
  console.log(JSON.stringify(await measure(rounds, secs)));
} else if (mode === 'inflate') {
  const targets = Object.fromEntries(rest.map((a) => a.split('=')).map(([k, v]) => [k, Number(v)]));
  const st = await inflate(targets);
  console.log(JSON.stringify(st));
  console.log(JSON.stringify(await snapshot(), null, 1));
}
await browser.close().catch(() => {});
process.exit(0);
