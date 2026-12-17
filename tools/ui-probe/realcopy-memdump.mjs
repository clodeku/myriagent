// 實機資料副本：網頁顯示程序的記憶體分在哪些配置器（Chrome memory-infra 的傾印：partition_alloc、blink_gc、v8、malloc、cc、skia、
// font_caches、discardable…）。JS 的 heap snapshot 看不到 PartitionAlloc、malloc、繪製與字型快取，串流時記憶體長在哪要看這個。
// 用法：node realcopy-memdump.mjs <埠> [--gc]（--gc：先強制回收一次再傾印）
import { chromium } from 'playwright';

const argv = process.argv.slice(2);
const gc = argv.includes('--gc');
const port = argv.find((a) => /^\d+$/.test(a)) || '9561';
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
let page = null;
for (const c of browser.contexts()) for (const p of c.pages()) if (p.url().includes('myriagent.local/index.html')) page = p;
if (!page) throw new Error('找不到 app 的頁面');
const cdp = await page.context().newCDPSession(page);
if (gc) { await cdp.send('HeapProfiler.enable'); await cdp.send('HeapProfiler.collectGarbage'); await sleep(1500); }
const bcdp = await browser.newBrowserCDPSession();
const events = [];
bcdp.on('Tracing.dataCollected', (d) => events.push(...d.value));
const done = new Promise((r) => bcdp.once('Tracing.tracingComplete', r));
await bcdp.send('Tracing.start', {
  transferMode: 'ReportEvents',
  traceConfig: { includedCategories: ['disabled-by-default-memory-infra'], excludedCategories: ['*'], memoryDumpConfig: { triggers: [] } },
});
await sleep(500);
const res = await bcdp.send('Tracing.requestMemoryDump', { deterministic: true, levelOfDetail: 'detailed' });
await sleep(500);
await bcdp.send('Tracing.end');
await done;
const { processInfo } = await bcdp.send('SystemInfo.getProcessInfo');
const rendererPids = new Set(processInfo.filter((p) => String(p.type).toLowerCase() === 'renderer').map((p) => p.id));
const gpuPids = new Set(processInfo.filter((p) => String(p.type).toLowerCase() === 'gpu').map((p) => p.id));
console.log('dump ok', res.success, 'renderer pids', [...rendererPids].join(','), 'gpu', [...gpuPids].join(','));
for (const e of events) {
  if (e.ph !== 'v' || !e.args || !e.args.dumps) continue;
  const who = rendererPids.has(e.pid) ? 'renderer' : gpuPids.has(e.pid) ? 'gpu' : null;
  if (!who) continue;
  const ad = e.args.dumps.allocators || {};
  const size = (name) => { const a = ad[name]; if (!a || !a.attrs || !a.attrs.size) return 0; return parseInt(a.attrs.size.value, 16); };
  const tops = Object.keys(ad).filter((k) => !k.includes('/')).map((k) => [k, size(k)]).filter(([, s]) => s > 0).sort((a, b) => b[1] - a[1]);
  const pm = e.args.dumps.process_totals || {};
  console.log(`\n== ${who} pid ${e.pid} private_footprint ${pm.private_footprint_bytes ? (parseInt(pm.private_footprint_bytes, 16) / 1048576).toFixed(0) : '?'} MB ==`);
  for (const [k, s] of tops) console.log(`${(s / 1048576).toFixed(1).padStart(9)} MB  ${k}`);
  // 第二層：大的配置器底下的子項
  const subs = Object.keys(ad).filter((k) => k.split('/').length === 2 || (k.startsWith('partition_alloc/partitions/') && k.split('/').length === 3)).map((k) => [k, size(k)]).filter(([, s]) => s > 8 * 1048576).sort((a, b) => b[1] - a[1]);
  for (const [k, s] of subs.slice(0, 25)) console.log(`   ${(s / 1048576).toFixed(1).padStart(9)} MB  ${k}`);
}
await browser.close().catch(() => {});
process.exit(0);
