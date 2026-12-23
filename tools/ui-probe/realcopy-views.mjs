// 實機資料副本（realcopy.ps1）：對話照執行中的頻率更新時切到儀表板、排程，量主執行緒每秒畫幾格（2026-12-23）。
// 找到的事：停放中的側欄、面板裡剛開始的循環動畫合成器不接，整頁一直每秒近六十格。
// 用法：node realcopy-views.mjs [埠 9557] [--views schedules,dashboard] [--web old=<舊的 Web 資料夾> --web new=../../src/Myriagent/Web] [--off stats] [--stack]
// 每個情境重新載入一次頁面，只用追蹤、不讀也不碰動畫：讀 getAnimations、把動畫暫停再播，本身就會讓停放中的動畫開始，量到的是自己造成的。
// --stack：列出切過去之後逼瀏覽器當場算樣式、排版的呼叫堆疊
import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { chromium } from 'playwright';

const argv = process.argv.slice(2);
const take = (name, dflt) => { const i = argv.indexOf(name); if (i < 0) return dflt; return argv.splice(i, 2)[1]; };
const webs = [];
for (let i = argv.indexOf('--web'); i >= 0; i = argv.indexOf('--web')) { const v = argv.splice(i, 2)[1], k = v.indexOf('='); webs.push({ name: v.slice(0, k), dir: v.slice(k + 1) }); }
const views = String(take('--views', 'schedules,dashboard')).split(',').filter(Boolean);
const off = String(take('--off', 'stats'));
const showStack = argv.includes('--stack');
const port = argv.find((a) => /^\d+$/.test(a)) || '9557';
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const TYPES = { js: 'text/javascript', css: 'text/css' };

const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
const page = browser.contexts()[0].pages().find((p) => p.url().includes('index.html'));
const cdp = await page.context().newCDPSession(page);
let dir = null;
await page.route('https://myriagent.local/*', async (route) => {
  const name = new URL(route.request().url()).pathname.slice(1), type = TYPES[name.split('.').pop()];
  const file = dir && type && /^[\w.-]+$/.test(name) ? path.join(dir, name) : null;
  if (!file || !fs.existsSync(file)) return route.continue();
  return route.fulfill({ body: fs.readFileSync(file), contentType: type });
});

async function trace(fn) {
  const events = [];
  const on = (e) => events.push(...e.value);
  cdp.on('Tracing.dataCollected', on);
  const done = new Promise((r) => cdp.once('Tracing.tracingComplete', r));
  await cdp.send('Tracing.start', { transferMode: 'ReportEvents', traceConfig: { includedCategories: ['devtools.timeline', 'blink', 'blink.animations',
    'disabled-by-default-devtools.timeline', 'disabled-by-default-devtools.timeline.stack'] } });
  await fn();
  await cdp.send('Tracing.end');
  await done;
  cdp.off('Tracing.dataCollected', on);
  return events;
}
const span = (events) => { let a = Infinity, z = 0; for (const e of events) if (e.ts) { a = Math.min(a, e.ts); z = Math.max(z, e.ts); } return [a, z]; };
const fps = (events, a, z) => Math.round(events.filter((e) => e.name === 'WebFrameWidgetImpl::UpdateLifecycle' && e.ph === 'X' && e.ts >= a && e.ts < z).length / ((z - a) / 1e6));
const view = (v) => page.click(`#viewSwitch [data-view="${v}"]`);

for (const v of views) for (const w of webs.length ? webs : [{ name: '目前', dir: null }]) {
  dir = w.dir ? path.resolve(w.dir) : null;
  await page.reload({ waitUntil: 'domcontentloaded' });
  await sleep(3500);
  await view('chat');
  await sleep(2000);
  const live = spawn('node', ['realcopy-live.mjs', port, '--hold', '8', '--off', off], { stdio: 'ignore' });
  await sleep(3000);
  const busy = await trace(async () => { await view(v); await sleep(7500); });
  await new Promise((r) => (live.exitCode === null ? live.on('exit', r) : r()));
  await sleep(500);
  const idle = await trace(() => sleep(1000));
  const [t0, t1] = span(busy);
  console.log(w.name, v, '派送中', fps(busy, t1 - 4.5e6, t1 - 1.5e6), '停下後', fps(idle, ...span(idle)), '（格／秒）');
  if (!showStack) continue;
  const groups = {};
  for (const e of busy) {
    if (e.ph !== 'X' || !['UpdateLayoutTree', 'Layout'].includes(e.name) || e.ts < t0 + 1.2e6) continue;
    const stack = e.args?.beginData?.stackTrace || [];
    if (!stack.length) continue;
    const g = groups[e.name + ' ' + stack.slice(0, 4).map((x) => (x.functionName || '?') + '@' + String(x.url).split('/').pop() + ':' + x.lineNumber).join(' < ')] ||= { n: 0, el: 0 };
    g.n++;
    g.el += e.args?.elementCount || 0;
  }
  for (const [k, g] of Object.entries(groups).sort((a, b) => b[1].el - a[1].el).slice(0, 8)) console.log('   ', g.n + ' 次', g.el + ' 個元素', k);
}
await page.unroute('https://myriagent.local/*');
await page.reload({ waitUntil: 'domcontentloaded' });
process.exit(0);
