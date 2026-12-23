// 實機資料副本（realcopy.ps1）：在頁面裡派送「平常使用中」的宿主訊息，量網頁的持續耗用（2026-12-23）。
// realcopy-stream.mjs 只送項目；這裡連標頭的執行中、燈號與 CPU 波形、帳戶卡、token、對話清單、已配對的電腦狀態（五台＋伺服器）一起送，
// 所以執行中的動畫、每秒的更新都在，量到的比例和使用中的 app 相同。
// 用法：node realcopy-live.mjs [埠 9557] [--rounds 3] [--secs 5] [--css <檔>…] [--off item,activity,stats,flows,leds,cpu,tokens,accounts,convs,header] [--show 4] [--hide 2]
//       [--web <名稱>=<網頁資料夾>…] [--phases] [--inv] [--frames] [--raw <檔>] [--hold <秒>] [--stop]
// --web：由偵錯連線攔下 https://myriagent.local/ 的檔案、改給那個資料夾的（src/Myriagent/Web，或 git worktree 的舊版），每回合依序換一份並重新載入頁面：
//   改網頁不必重開副本就能新舊交錯比；只給一份又給了 --css 時以那份當底、依序疊各個樣式。結束時照原本的重新載入。
// --css：每回合依序疊上「不疊」與各個檔案的 CSS（A/B）；--off：不送哪幾類（flows 是電腦狀態的資料流、leds 與 cpu 是 activity 裡的燈號與波形）；--phases：另列主執行緒各階段；--inv：另列樣式失效的原因；--raw：存整份追蹤（trace-threadtime.py 等離線分析）
import fs from 'node:fs';
import path from 'node:path';
import { chromium } from 'playwright';
import { phases } from './realcopy-trace.mjs';

const argv = process.argv.slice(2);
const take = (name, dflt) => { const i = argv.indexOf(name); if (i < 0) return dflt; return argv.splice(i, 2)[1]; };
const flag = (name) => { const i = argv.indexOf(name); if (i < 0) return false; argv.splice(i, 1); return true; };
const cssFiles = [];
for (let i = argv.indexOf('--css'); i >= 0; i = argv.indexOf('--css')) cssFiles.push(...argv.splice(i, 2).slice(1));
const rounds = Number(take('--rounds', 3)), secs = Number(take('--secs', 5));
const off = String(take('--off', '')).split(',').filter(Boolean);
const webs = [];
for (let i = argv.indexOf('--web'); i >= 0; i = argv.indexOf('--web')) { const v = argv.splice(i, 2)[1], k = v.indexOf('='); webs.push({ name: v.slice(0, k), dir: v.slice(k + 1) }); }
const show = Number(take('--show', 4)), hide = Number(take('--hide', 2));
const raw = take('--raw', null);
const wantPhases = flag('--phases'), wantInv = flag('--inv'), stopOnly = flag('--stop');
const wantFrames = flag('--frames');
const hold = Number(take('--hold', 0)); // 只派送這麼多秒、不量（同時跑別的工具，例如 realcopy-anims.mjs；一次只能有一份追蹤）
const port = argv[0] || '9557';
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
let page = null;
for (const c of browser.contexts()) for (const p of c.pages()) if (p.url().includes('myriagent.local/index.html')) page = p;
if (!page) throw new Error('找不到 app 的頁面（副本還沒啟動好？）');
const bcdp = await browser.newBrowserCDPSession();
const cdp = await page.context().newCDPSession(page);

/**
 * 每一格主執行緒畫面是誰要的、花多少執行緒時間（tdur：電腦滿載時排隊的時間不算）：依「上一格之後哪些網頁程式改了 DOM」分類
 * （失效追蹤的堆疊最上層），列每類幾格、各階段平均毫秒。做法同 trace-frames.py，直接在這裡算完
 */
async function frames(cdp, secs) {
  const events = [];
  const onData = (e) => events.push(...e.value);
  cdp.on('Tracing.dataCollected', onData);
  const done = new Promise((resolve) => cdp.once('Tracing.tracingComplete', resolve));
  await cdp.send('Tracing.start', { transferMode: 'ReportEvents', traceConfig: { includedCategories: ['devtools.timeline', 'disabled-by-default-devtools.timeline', 'disabled-by-default-devtools.timeline.stack', 'disabled-by-default-devtools.timeline.invalidationTracking', 'blink', 'cc', 'blink.animations'], excludedCategories: ['*'] } });
  await sleep(secs * 1000);
  await cdp.send('Tracing.end');
  await done;
  cdp.off('Tracing.dataCollected', onData);
  const main = events.find((e) => e.ph === 'M' && e.name === 'thread_name' && e.args?.name === 'CrRendererMain');
  const evs = events.filter((e) => e.pid === main.pid && e.tid === main.tid && e.ts).sort((a, b) => a.ts - b.ts);
  const INV = new Set(['ScheduleStyleInvalidationTracking', 'StyleRecalcInvalidationTracking', 'LayoutInvalidationTracking', 'StyleInvalidatorInvalidationTracking', 'PaintInvalidationTracking']);
  const PH = ['UpdateLayoutTree', 'Layout', 'PrePaint', 'Paint', 'PaintArtifactCompositor::Update', 'Layerize', 'Commit'];
  const lifes = evs.filter((e) => e.ph === 'X' && e.name === 'WebFrameWidgetImpl::UpdateLifecycle');
  const topOf = (st) => { for (const x of st || []) { const u = String(x.url || ''); if (u.includes('myriagent.local')) return u.split('/').pop() + ' ' + (x.functionName || '?'); } return null; };
  const groups = new Map();
  const names = new Map(); // 動畫 id → 「名稱@元素」
  let anims = new Set(); // 上一格之後開始、換狀態、結束的動畫（沒有程式改畫面的那些格就是它們要的）
  let why = new Set();
  const ph = PH.map(() => 0);
  let end = -1, cur = null;
  const total = PH.map(() => 0);
  for (const e of evs) {
    if (e.name === 'Animation') {
      const d = e.args?.data || {}, id = e.id2?.local || e.id || d.id;
      if (d.name || d.nodeName) names.set(id, (d.name || 'waapi') + '@' + String(d.nodeName || '').replace(/^\w+ class='([^']*)'.*/, '.$1').slice(0, 40));
      anims.add((names.get(id) || '?') + ' ' + (d.state || (e.ph === 'e' ? 'end' : e.ph)));
      continue;
    }
    if (INV.has(e.name)) { const t = topOf(e.args?.data?.stackTrace); if (t) why.add(t); }
    if (e.ph !== 'X') continue;
    const k = PH.indexOf(e.name);
    if (k >= 0) { ph[k] += (e.tdur || 0) / 1000; total[k] += (e.tdur || 0) / 1000; }
    if (e.name === 'WebFrameWidgetImpl::UpdateLifecycle') { cur = e; end = e.ts + e.dur; }
    if (e.name === 'Commit' || (cur && e.ts > end && e.name === 'RunTask')) {
      if (!cur) continue;
      const key = [...why].sort().join(' + ') || '（沒有網頁程式改畫面）' + [...new Set([...anims].map((x) => x.replace(/\s+/g, ' ')))].sort().slice(0, 6).join('、');
      const g = groups.get(key) || { n: 0, ms: 0, ph: PH.map(() => 0) };
      g.n++; g.ms += (cur.tdur || 0) / 1000; ph.forEach((x, i) => { g.ph[i] += x; });
      groups.set(key, g); why = new Set(); anims = new Set(); ph.fill(0); cur = null;
    }
  }
  console.log(`畫面 ${(lifes.length / secs).toFixed(1)} 格／秒；各階段執行緒時間 ms／秒：` + PH.map((n, i) => `${n.split('::')[0].slice(0, 16)} ${(total[i] / secs).toFixed(0)}`).join('、'));
  for (const [k, g] of [...groups].sort((a, b) => b[1].ms - a[1].ms).slice(0, 14)) {
    console.log(`${(g.n / secs).toFixed(1).padStart(5)} 格／秒  每格 ${(g.ms / g.n).toFixed(1)} ms  ${k.slice(0, 200)}`);
    console.log('        ' + PH.map((n, i) => `${n === 'PaintArtifactCompositor::Update' ? 'PAC' : n.slice(0, 9)}=${(g.ph[i] / g.n).toFixed(2)}`).join(' '));
  }
}

/** 頁面內：開始派送（已經在送就先停）。真的標頭、帳戶、清單從網頁自己的狀態拿，只改執行中的部分 */
async function start({ off, show, hide }) {
  if (window.__live) { clearInterval(window.__live.timer); window.__live = null; }
  const [{ state }, ws] = await Promise.all([import('/store.js'), import('/workspace.js')]);
  const wv = window.chrome.webview;
  const send = (data) => wv.dispatchEvent(new MessageEvent('message', { data }));
  const copy = (x) => JSON.parse(JSON.stringify(x));
  const on = (k) => !off.includes(k);
  const secs = [...document.querySelectorAll('section.conv[data-conv]')];
  const visible = secs.filter((s) => !s.hidden && s.offsetParent !== null).map((s) => s.dataset.conv);
  const hidden = secs.map((s) => s.dataset.conv).filter((id) => !visible.includes(id));
  const find = typeof ws.getConv === 'function' ? ws.getConv : null;
  const loaded = hidden.filter((id) => { const c = find && find(id); return c && c.header; });
  const ids = [...visible.slice(0, show), ...loaded.slice(0, hide)];
  const headers = Object.fromEntries(ids.map((id) => [id, copy(find(id).header)]));
  const t0 = Date.now();
  const convs = copy(state.conversations);
  for (const c of convs) if (ids.includes(c.id)) c.running = true;
  const accounts = copy(state.accounts);
  for (const a of accounts) {
    const mine = ids.filter((id) => headers[id].accountId === a.id).length;
    a.sessions = Object.assign({}, a.sessions, { running: mine });
  }
  const tokens = copy(state.tokens);
  const GB = 1024 ** 3;
  const names = ['DEMO-PC-1', 'DEMO-PC-2', 'DEMO-PC-3', 'DEMO-PC-4', 'HUB-PC'];
  const did = (k) => 'd_' + k + '123456789ABCDEFGHJKMNPQRS';
  if (on('stats')) {
    state.remote = { mode: 'desktop', deviceId: did(0), sync: null, devices: names.map((name, k) => ({
      id: did(k), name, signedName: name, self: k === 0, machineName: name, appVersion: '0.2.1', fingerprint: 'K7QF-M2X' + k, keyStorage: 'tpm', online: true,
      lastSeenAt: t0, remoteControlLevel: 'Control', allowRemoteFullAccess: true, verified: true, revoked: null })) };
    send({ type: 'devices', devices: state.remote.devices });
    window.chrome.webview.postMessage({ cmd: 'monitor', on: false }); // 真的宿主只有這台的資料：停下，由這裡送
  }
  // 副本的宿主自己也在送燈號（整台電腦的網路，每 500 ms）：跟它說沒有看得到的對話就不送，由這裡照執行中的頻率送
  window.chrome.webview.postMessage({ cmd: 'visible', conversationIds: [] });
  const w = (a, b, p, k) => a + (b - a) * (0.5 + 0.5 * Math.sin(k / p));
  const box = (i, k) => ({ id: did(i), self: i === 0, name: i === 0 ? names[0] : null, seq: Math.floor(k / (i ? 2 : 1)), ageMs: 300 + i * 200,
    cpu: Math.round(w(20 + i * 9, 60 + i * 8, 2.1 + i, k) * 10) / 10, cores: 16, cpuName: 'Demo CPU 16-Core Processor',
    memUsed: Math.round(w(60, 80, 5, k) * GB), memTotal: 96 * GB, disks: [{ name: 'C:', used: 1500 * GB, total: 2000 * GB }, { name: 'D:', used: 2 * 1024 * GB, total: 4 * 1024 * GB }],
    netRx: Math.round(w(40_000, 2_600_000, 2.3 + i, k)), netTx: Math.round(w(9_000, 420_000, 4.1, k)), rttMs: Math.round(w(18, 90, 2.7 + i, k)), uptimeSec: 3 * 86400 + k,
    gpus: [{ name: 'Demo GPU', util: Math.round(w(5, 62, 2.5 + i, k) * 10) / 10, memUsed: Math.round(w(6, 12, 5, k) * GB), memTotal: 16 * GB }], cpuTemp: Math.round(w(48, 88, 3.7 + i, k) * 10) / 10, cpuTempSource: 'hwinfo' });
  const stats = (k) => ({ type: 'deviceStats', devices: names.map((_, i) => box(i, k)),
    hub: { name: 'HUB-PC', seq: k, ageMs: 500, cpu: Math.round(w(4, 31, 2.9, k) * 10) / 10, cores: 8, cpuName: 'Demo Server CPU', memUsed: Math.round(w(41, 47, 6, k) * GB), memTotal: 64 * GB,
      disks: [{ name: 'C:', used: 400 * GB, total: 1000 * GB }, { name: 'D:', used: 3 * 1024 * GB, total: 4 * 1024 * GB }], netRx: Math.round(w(60_000, 1_900_000, 2.6, k)), netTx: Math.round(w(120_000, 3_600_000, 3.4, k)), uptimeSec: 10 * 86400 + k, devices: 5, browsers: 2 },
    flows: on('flows') ? { links: [{ id: did(0), up: 60_000, down: 30_000 }, { id: did(1), up: 20_000, down: 4_000 }], peers: [] } : null });
  if (on('stats')) for (let k = -40; k < 0; k++) send(stats(k));
  // 一個執行中的對話 5 秒一輪：先 2 秒串流的回覆（每 50 ms 長一點、藏起來的每 500 ms），再 2.5 秒等一個工具，最後半秒思考中；各對話錯開。
  // 一輪剛好等於預設的量測窗（--secs 5），所以每個窗的內容都一樣，前後才比得出來（第一版一輪 30 秒，同一版兩個窗可以差五成）
  const text = '這是串流中的回覆文字，說明目前查到的原因與接下來要改的地方，';
  let tick = 0;
  const run = t0.toString(36); // 每次重跑用新的項目 id：沿用的話更新的是上一次留在很上面的項目
  const used = {};
  const L = (window.__live = { ids, sent: {}, timer: 0 });
  const out = (m) => { L.sent[m.type] = (L.sent[m.type] || 0) + 1; send(m); };
  const head = (id, status, k) => {
    used[id] = (used[id] || 60_000) + 900;
    out({ type: 'header', conversationId: id, header: Object.assign({}, headers[id], { running: true, startedAt: t0 - 90_000, status, turnLive: true, lastTurn: `輸入 ${(120000 + k * 37).toLocaleString('en-US')}・輸出 ${(2000 + k * 3).toLocaleString('en-US')} tokens`,
      context: { used: used[id], window: 1_000_000, percent: Math.round(used[id] / 1000) / 10, autoCompactAt: 967_000, severity: 'ok' } }) });
  };
  L.timer = setInterval(() => {
    tick++;
    ids.forEach((id, i) => {
      const seen = visible.includes(id);
      const t = tick + i * 23, cyc = t % 100, n = Math.floor(t / 100);
      if (on('item') && cyc < 40 && (seen || t % 10 === 0)) {
        const chars = cyc * 30;
        let html = '';
        const full = text.repeat(Math.ceil(chars / text.length) + 1).slice(0, chars + 1);
        for (let p = 0; p < full.length; p += 220) html += '<p>' + full.slice(p, p + 220) + '</p>';
        out({ type: 'item', conversationId: id, item: { id: id + '-lv' + run + 'a' + n, seq: 8e15 + n * 10, kind: 'Assistant', status: cyc >= 38 ? 'Done' : 'Running', time: Date.now(), html } });
      }
      if (on('item') && (cyc === 40 || cyc === 90)) {
        const done = cyc === 90;
        out({ type: 'item', conversationId: id, item: { id: id + '-lv' + run + 't' + n, seq: 8e15 + n * 10 + 1, kind: 'Tool', status: done ? 'Done' : 'Running', time: Date.now(), toolKind: 'bash', toolName: '執行指令', title: 'dotnet test #' + n, detail: 'command: dotnet test', output: done ? 'ok\n'.repeat(200) : null } });
      }
      if (on('header') && (cyc === 0 || cyc === 40 || cyc === 90)) head(id, cyc === 0 ? '撰寫回覆…' : cyc === 40 ? '執行指令：dotnet test #' + n : '思考中…', t);
      if (on('convs') && cyc === 90) out({ type: 'conversations', items: copy(convs) });
    });
    if (on('activity') && tick % 5 === 0) out({ type: 'activity', ms: 250, net: on('leds') ? { rx: 4000 + (tick % 7) * 900, tx: 1000 + (tick % 5) * 300 } : { rx: 0, tx: 0 },
      conversations: ids.filter((id) => visible.includes(id)).map((id, i) => ({ id, data: on('leds') && (tick + i * 23) % 100 < 40 ? 5000 : 0, disk: on('leds') && tick % 3 ? 8192 : 0,
        ...(on('cpu') ? { cpu: Math.round(w(0.5, 14, 6 + i, tick) * 10) / 10, mem: 734003200 + i * 5e7 } : {}) })) });
    if (on('tokens') && tokens && tick % 20 === 0) { for (const a of Object.values(tokens.accounts || {})) if (a && a.today) { a.today.input += 1234; a.today.output += 56; } out({ type: 'tokens', tokens: copy(tokens) }); }
    if (on('accounts') && tick % 60 === 0) out({ type: 'accounts', accounts: copy(accounts) });
    if (on('stats') && tick % 20 === 0) out(stats(tick / 20));
  }, 50);
  ids.forEach((id, i) => head(id, '執行指令：dotnet test', i));
  send({ type: 'accounts', accounts: copy(accounts) });
  send({ type: 'conversations', items: copy(convs) });
  return { ids: ids.map((x) => x.slice(0, 8)), visible: visible.length, elements: document.getElementsByTagName('*').length };
}
const stop = () => page.evaluate(() => { if (window.__live) { clearInterval(window.__live.timer); const s = window.__live.sent; window.__live = null; return s; } return null; });
if (stopOnly) { console.log(await stop()); process.exit(0); }

/** 換一份網頁檔並重新載入（null＝副本自己的）；等看得到的對話都載入 */
let webDir = null;
const TYPES = { '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.html': 'text/html; charset=utf-8', '.svg': 'image/svg+xml', '.woff2': 'font/woff2', '.png': 'image/png' };
async function useWeb(dir) {
  webDir = dir;
  await page.reload({ waitUntil: 'domcontentloaded' });
  await page.waitForFunction(() => { const v = [...document.querySelectorAll('section.conv[data-conv]')].filter((s) => !s.hidden && s.offsetParent !== null); return v.length > 0 && v.every((s) => s.querySelector('.items > *')); }, null, { timeout: 30000 }).catch(() => console.log('有對話還沒載入，照樣量'));
  await sleep(2500);
}
if (webs.length) await page.route('https://myriagent.local/*', async (route) => {
  const u = new URL(route.request().url()), name = u.pathname === '/' ? 'index.html' : u.pathname.slice(1);
  const f = webDir && /^[\w.-]+$/.test(name) ? path.join(webDir, name) : null;
  if (!f || !fs.existsSync(f)) return route.continue();
  // CSP 等標頭照宿主原本的回應：index.html 不換（改 index.html 時另外重開副本）
  if (name === 'index.html') return route.continue();
  return route.fulfill({ status: 200, contentType: TYPES[path.extname(f)] || 'application/octet-stream', body: fs.readFileSync(f) });
});
if (!webs.length) console.log(JSON.stringify(await page.evaluate(start, { off, show, hide })));
if (hold) { if (webs.length) { await useWeb(path.resolve(webs[0].dir)); await page.evaluate(start, { off, show, hide }); } await sleep(hold * 1000); console.log('sent', JSON.stringify(await stop())); process.exit(0); }
await sleep(4000);

async function procs() {
  const { processInfo } = await bcdp.send('SystemInfo.getProcessInfo');
  const s = { renderer: 0, gpu: 0 };
  for (const p of processInfo) { const t = String(p.type).toLowerCase(); if (t in s) s[t] += p.cpuTime; }
  return s;
}
await cdp.send('Performance.enable', { timeDomain: 'threadTicks' });
const metric = (m, k) => (m.metrics.find((x) => x.name === k) || { value: 0 }).value;
const setCss = (css) => page.evaluate((text) => {
  let el = document.getElementById('realcopy-ab');
  if (!text) { if (el) el.remove(); return; }
  if (!el) { el = document.createElement('style'); el.id = 'realcopy-ab'; document.head.appendChild(el); }
  el.textContent = text;
}, css);
// 只給一份網頁又給了樣式：以那份網頁當底，依序疊各個樣式
const variants = webs.length && !(webs.length === 1 && cssFiles.length) ? webs.map((w) => ({ name: w.name, css: null, web: path.resolve(w.dir) }))
  : [{ name: 'base', css: null }, ...cssFiles.map((f) => ({ name: path.basename(f, '.css'), css: fs.readFileSync(f, 'utf8') }))];
const FRAME_SECS = Number(process.env.MYRIAGENT_LIVE_FRAME_SECS || 2.5);
const rows = {};
if (webs.length && !variants[0].web) { await useWeb(path.resolve(webs[0].dir)); console.log(JSON.stringify(await page.evaluate(start, { off, show, hide }))); await sleep(4000); }
for (let r = 0; r < rounds; r++) for (const v of variants) {
  if (v.web) {
    if (webDir !== v.web) await useWeb(v.web);
    const s = await page.evaluate(start, { off, show, hide });
    if (r === 0) console.log(v.name, JSON.stringify(s));
    await sleep(4000);
  } else if (variants.length > 1) { await setCss(v.css); await sleep(1500); }
  // CPU 在沒有追蹤的時候量（追蹤會把每一格灌水兩三倍），影格另外開 2 秒最輕的追蹤數
  const m0 = await cdp.send('Performance.getMetrics'), c0 = await procs(), t0 = Date.now();
  await sleep(secs * 1000);
  const m1 = await cdp.send('Performance.getMetrics'), c1 = await procs(), dt = (Date.now() - t0) / 1000;
  const events = [];
  const onData = (e) => events.push(...e.value);
  cdp.on('Tracing.dataCollected', onData);
  const done = new Promise((resolve) => cdp.once('Tracing.tracingComplete', resolve));
  const f0 = Date.now();
  await cdp.send('Tracing.start', { traceConfig: { includedCategories: ['devtools.timeline', 'blink'] }, transferMode: 'ReportEvents' });
  await sleep(FRAME_SECS * 1000);
  const ft = (Date.now() - f0) / 1000;
  await cdp.send('Tracing.end');
  await done;
  cdp.off('Tracing.dataCollected', onData);
  const mains = new Set(events.filter((e) => e.ph === 'M' && e.name === 'thread_name' && e.args?.name === 'CrRendererMain').map((e) => e.pid + ':' + e.tid));
  const xs = events.filter((e) => mains.has(e.pid + ':' + e.tid) && e.ph === 'X');
  const td = (k) => Math.round(xs.filter((e) => e.name === k).reduce((a, e) => a + (e.tdur || 0), 0) / 1000 / ft);
  // 每一次的中位數（毫秒、執行緒時間）：電腦忙的時候比合計穩
  const med = (k) => { const a = xs.filter((e) => e.name === k && e.tdur).map((e) => e.tdur / 1000).sort((x, y) => x - y); return a.length ? +a[a.length >> 1].toFixed(2) : 0; };
  const perSec = (k) => +(xs.filter((e) => e.name === k).length / ft).toFixed(1);
  const rate = (k) => +((metric(m1, k) - metric(m0, k)) / dt).toFixed(1), per = (k) => Math.round((metric(m1, k) - metric(m0, k)) * 1000 / dt);
  const row = { frames: perSec('WebFrameWidgetImpl::UpdateLifecycle'), layerize: perSec('PaintArtifactCompositor::Update'), main: per('ThreadTime'), script: per('ScriptDuration'), style: per('RecalcStyleDuration'), layout: per('LayoutDuration'), layouts: rate('LayoutCount'), styles: rate('RecalcStyleCount'),
    tPre: td('PrePaint'), tPaint: td('Paint'), tLayerize: td('Layerize'), tCommit: td('Commit'), mLife: med('WebFrameWidgetImpl::UpdateLifecycle'), mPac: med('PaintArtifactCompositor::Update'), mPre: med('PrePaint'), mPaint: med('Paint'), mCommit: med('Commit'), mStyle: med('UpdateLayoutTree'),
    renderer: Math.round((c1.renderer - c0.renderer) * 1000 / dt), gpu: Math.round((c1.gpu - c0.gpu) * 1000 / dt) };
  (rows[v.name] ??= []).push(row);
  console.log(v.name.padEnd(16), 'r' + (r + 1), JSON.stringify(row));
}
if (variants.length > 1 && !variants[0].web) await setCss(null);
const median = (a) => a.slice().sort((x, y) => x - y)[Math.floor(a.length / 2)];
for (const [name, list] of Object.entries(rows)) console.log('median', name.padEnd(16), JSON.stringify(Object.fromEntries(Object.keys(list[0]).map((k) => [k, median(list.map((x) => x[k]))]))));
if (wantPhases || wantInv) await phases(cdp, secs, wantInv);
if (wantFrames) await frames(cdp, secs);
if (raw) {
  if (cssFiles.length === 1) { await setCss(fs.readFileSync(cssFiles[0], 'utf8')); await sleep(1500); } // 只給一份樣式時，追蹤的是疊上它之後的
  const events = [];
  const onData = (e) => events.push(...e.value);
  cdp.on('Tracing.dataCollected', onData);
  const done = new Promise((resolve) => cdp.once('Tracing.tracingComplete', resolve));
  await cdp.send('Tracing.start', { transferMode: 'ReportEvents', traceConfig: { includedCategories: ['toplevel', 'devtools.timeline', 'disabled-by-default-devtools.timeline', 'blink', 'cc', 'viz', 'gpu', 'blink.animations'], excludedCategories: ['*'] } });
  await sleep(secs * 1000);
  await cdp.send('Tracing.end');
  await done;
  cdp.off('Tracing.dataCollected', onData);
  fs.writeFileSync(raw, JSON.stringify({ traceEvents: events }));
  console.log('raw', raw, events.length);
}
console.log('sent', JSON.stringify(await stop()));
if (webs.length) { await page.unroute('https://myriagent.local/*'); await page.reload({ waitUntil: 'domcontentloaded' }); }
process.exit(0);
