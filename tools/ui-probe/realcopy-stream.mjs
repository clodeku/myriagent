// 實機資料副本（realcopy.ps1）：在頁面裡派送合成的宿主串流（chrome.webview 是 EventTarget，派送 message 事件就等於宿主送來的訊息），
// 量長時間串流時網頁顯示程序的記憶體與 CPU 會不會一直長（2026-12-17）。
// 用法：node realcopy-stream.mjs <埠> <分鐘> [每幾秒記一筆 30] [--ids a,b,c（對話 id 前 8 碼；預設看得到的對話）] [--heap 檔名前綴（開始與結束各存一份 heap snapshot）] [--phases 秒（開始串流後第幾秒錄一段 4 秒的追蹤）]
// 串流的形狀同 perf-probe 的 startMultiStream：每 50 ms 一段越來越長的回覆、每 3 秒一個工具（開始、結束）；只送 item，不送 header（副本拿不到真的 header）。
import fs from 'node:fs';
import { chromium } from 'playwright';
import { phases } from './realcopy-trace.mjs';

const argv = process.argv.slice(2);
const opt = (name) => { const i = argv.indexOf(name); if (i < 0) return null; const v = argv[i + 1]; argv.splice(i, 2); return v; };
const idsArg = opt('--ids');
const heapPrefix = opt('--heap');
const phasesAt = opt('--phases'); // 開始串流後第幾秒錄一段 4 秒的追蹤（同一個連線；另開一個連線量會讓頁面的計時器停住）
const [port = '9561', minutes = '5', every = '30'] = argv;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
let page = null;
for (const c of browser.contexts()) for (const p of c.pages()) if (p.url().includes('myriagent.local/index.html')) page = p;
if (!page) throw new Error('找不到 app 的頁面');
const bcdp = await browser.newBrowserCDPSession();
const cdp = await page.context().newCDPSession(page);
await cdp.send('Performance.enable', { timeDomain: 'threadTicks' });
{
  const m = /^(\d+)x(\d+)@([\d.]+)$/.exec(process.env.MYRIAGENT_GROWTH_VIEWPORT || '3072x1656@1.25');
  if (m) await cdp.send('Emulation.setDeviceMetricsOverride', { width: +m[1], height: +m[2], deviceScaleFactor: +m[3], mobile: false });
}
const metric = (m, k) => (m.metrics.find((x) => x.name === k) || { value: 0 }).value;
async function procs() {
  const { processInfo } = await bcdp.send('SystemInfo.getProcessInfo');
  const s = { renderer: 0, gpu: 0, rendererPid: 0 };
  for (const p of processInfo) {
    const t = String(p.type).toLowerCase();
    if (t === 'renderer') { s.renderer += p.cpuTime; s.rendererPid = p.id; }
    if (t === 'gpu') s.gpu += p.cpuTime;
  }
  return s;
}
async function heapSnapshot(file) {
  const out = fs.createWriteStream(file);
  const onChunk = (d) => out.write(d.chunk);
  cdp.on('HeapProfiler.addHeapSnapshotChunk', onChunk);
  await cdp.send('HeapProfiler.enable');
  await cdp.send('HeapProfiler.collectGarbage');
  await cdp.send('HeapProfiler.takeHeapSnapshot', { reportProgress: false });
  cdp.off('HeapProfiler.addHeapSnapshotChunk', onChunk);
  await new Promise((r) => out.end(r));
}

const ids = idsArg ? idsArg.split(',') : await page.evaluate(() => [...document.querySelectorAll('section.conv[data-conv]')].filter((s) => !s.hidden && s.offsetParent !== null).map((s) => s.dataset.conv));
const full = await page.evaluate((short) => short.map((x) => { const s = [...document.querySelectorAll('section.conv[data-conv]')].find((e) => e.dataset.conv.startsWith(x)); return s ? s.dataset.conv : null; }).filter(Boolean), ids);
console.log('streaming into', full.map((x) => x.slice(0, 8)).join(' '));
if (heapPrefix) await heapSnapshot(heapPrefix + '-start.heapsnapshot');

await page.evaluate((ids) => {
  const wv = window.chrome && window.chrome.webview;
  if (!wv || typeof wv.dispatchEvent !== 'function') throw new Error('chrome.webview 不能派送事件');
  const send = (data) => wv.dispatchEvent(new MessageEvent('message', { data }));
  let tick = 0;
  const run = Date.now().toString(36); // 每次執行不同的項目 id：要量的是新增項目，不是更新上一輪留下的
  window.__growthStream = setInterval(() => {
    tick++;
    ids.forEach((id, k) => {
      const t = tick + k * 7, cyc = t % 60, n = Math.floor(t / 60);
      if (cyc < 40) {
        let html = '';
        for (let p = 0; p <= cyc / 4; p++) html += '<p>' + '這是串流中的回覆文字，'.repeat(8) + p + '</p>';
        if (cyc > 20) html += '<pre><code class="language-js">const a = ' + cyc + ';' + String.fromCharCode(10) + 'console.log(a);</code></pre>';
        send({ type: 'item', conversationId: id, item: { id: id + '-' + run + '-a' + n, seq: 9e15 + t, kind: 'Assistant', status: cyc === 39 ? 'Done' : 'Running', time: Date.now(), html } });
      }
      if (cyc === 40 || cyc === 55) {
        const done = cyc === 55;
        send({ type: 'item', conversationId: id, item: { id: id + '-' + run + '-t' + n, seq: 9e15 + t, kind: 'Tool', status: done ? 'Done' : 'Running', time: Date.now(), toolKind: 'bash', toolName: '執行指令', title: 'dotnet test #' + n, detail: 'command: dotnet test', output: done ? 'ok\n'.repeat(400) : null } });
      }
    });
  }, 50);
}, full);

const t0 = Date.now();
const p0 = await procs();
const m0 = await cdp.send('Performance.getMetrics');
let last = { t: t0, p: p0, m: m0 };
const rows = [];
if (phasesAt) setTimeout(() => { phases(cdp, 4, false).catch((e) => console.log('phases failed', e.message)); }, Number(phasesAt) * 1000);
while (Date.now() - t0 < Number(minutes) * 60000) {
  await sleep(Number(every) * 1000);
  const now = Date.now(), p = await procs(), m = await cdp.send('Performance.getMetrics');
  const dt = (now - last.t) / 1000;
  const priv = await (async () => { try { const { execSync } = await import('node:child_process'); return Math.round(Number(execSync(`powershell -NoProfile -Command "(Get-Process -Id ${p.rendererPid}).PrivateMemorySize64"`).toString().trim()) / 1048576); } catch { return -1; } })();
  const dom = await page.evaluate(() => document.getElementsByTagName('*').length);
  const row = {
    min: Math.round((now - t0) / 6000) / 10, task: Math.round((metric(m, 'TaskDuration') - metric(last.m, 'TaskDuration')) / dt * 1000), renderer: Math.round((p.renderer - last.p.renderer) / dt * 1000), gpu: Math.round((p.gpu - last.p.gpu) / dt * 1000),
    heapMB: Math.round(metric(m, 'JSHeapUsedSize') / 1048576), nodes: metric(m, 'Nodes'), elements: dom, listeners: metric(m, 'JSEventListeners'), privMB: priv,
  };
  rows.push(row);
  console.log(JSON.stringify(row));
  last = { t: now, p, m };
}
await page.evaluate(() => clearInterval(window.__growthStream));
if (heapPrefix) { await sleep(2000); await heapSnapshot(heapPrefix + '-end.heapsnapshot'); }
await browser.close().catch(() => {});
process.exit(0);
