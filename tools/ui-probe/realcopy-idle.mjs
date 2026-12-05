// 實機資料副本（realcopy.ps1）閒置時的耗用（2026-12-05）：不注入任何東西，量每秒的主執行緒影格（PrePaint）、
// 整頁重新分配合成圖層的次數（PaintArtifactCompositor::Update）、主執行緒 CPU（ThreadTime）、渲染與 GPU 程序的 CPU；量 N 回合取中位數。
// 換版前後比較時新舊交錯量（同一個資料夾一次只能開一份：結束、換 -App 再啟動，等穩定再量）。
// 用法：node realcopy-idle.mjs [埠 9555] [回合 5] [每回合秒數 5] [--css <檔案>…]
// --css：A/B 用，每回合依序疊上「不疊」與每個檔案的 CSS 各量一次（量完拿掉）；改法還沒寫進程式之前先看值不值得做
import fs from 'node:fs';
import path from 'node:path';
import { chromium } from 'playwright';

const argv = process.argv.slice(2);
const cssFiles = [];
for (let i = argv.indexOf('--css'); i >= 0; i = argv.indexOf('--css')) cssFiles.push(...argv.splice(i, 2).slice(1));
const port = argv[0] || '9555';
const rounds = Number(argv[1] || 5);
const secs = Number(argv[2] || 5);
const variants = [{ name: 'base', css: null }, ...cssFiles.map((f) => ({ name: path.basename(f, '.css'), css: fs.readFileSync(f, 'utf8') }))];
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
let page = null;
for (const c of browser.contexts()) for (const p of c.pages()) if (p.url().includes('myriagent.local/index.html')) page = p;
if (!page) throw new Error('找不到 app 的頁面（副本還沒啟動好？）');
const bcdp = await browser.newBrowserCDPSession();
const cdp = await page.context().newCDPSession(page);
await cdp.send('Performance.enable', { timeDomain: 'threadTicks' });
const metric = (m, k) => (m.metrics.find((x) => x.name === k) || { value: 0 }).value;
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

const setCss = (css) => page.evaluate((text) => {
  let el = document.getElementById('realcopy-ab');
  if (!text) { if (el) el.remove(); return; }
  if (!el) { el = document.createElement('style'); el.id = 'realcopy-ab'; document.head.appendChild(el); }
  el.textContent = text;
}, css);
const rows = {};
for (let r = 0; r < rounds; r++) for (const v of variants) {
  if (variants.length > 1) { await setCss(v.css); await sleep(1500); }
  const events = [];
  const onData = (e) => events.push(...e.value);
  cdp.on('Tracing.dataCollected', onData);
  const done = new Promise((resolve) => cdp.once('Tracing.tracingComplete', resolve));
  const m0 = await cdp.send('Performance.getMetrics');
  const c0 = await procs();
  const t0 = Date.now();
  await cdp.send('Tracing.start', { traceConfig: { includedCategories: ['devtools.timeline', 'blink'] }, transferMode: 'ReportEvents' });
  await sleep(secs * 1000);
  await cdp.send('Tracing.end');
  await done;
  cdp.off('Tracing.dataCollected', onData);
  const m1 = await cdp.send('Performance.getMetrics');
  const c1 = await procs();
  const dt = (Date.now() - t0) / 1000;
  const mains = new Set(events.filter((e) => e.ph === 'M' && e.name === 'thread_name' && e.args?.name === 'CrRendererMain').map((e) => e.pid + ':' + e.tid));
  const xs = events.filter((e) => mains.has(e.pid + ':' + e.tid) && e.ph === 'X');
  const perSec = (k) => +(xs.filter((e) => e.name === k).length / secs).toFixed(1);
  const row = {
    frames: perSec('PrePaint'),
    layerize: perSec('PaintArtifactCompositor::Update'),
    main: Math.round((metric(m1, 'ThreadTime') - metric(m0, 'ThreadTime')) * 1000 / dt),
    renderer: Math.round((c1.renderer - c0.renderer) * 1000 / dt),
    gpu: Math.round((c1.gpu - c0.gpu) * 1000 / dt),
  };
  (rows[v.name] ??= []).push(row);
  console.log(v.name, 'r' + (r + 1), JSON.stringify(row));
  await sleep(1000);
}
if (variants.length > 1) await setCss(null);
const median = (a) => a.slice().sort((x, y) => x - y)[Math.floor(a.length / 2)];
for (const [name, list] of Object.entries(rows)) console.log('median', name, JSON.stringify(Object.fromEntries(Object.keys(list[0]).map((k) => [k, median(list.map((x) => x[k]))]))));
process.exit(0);
