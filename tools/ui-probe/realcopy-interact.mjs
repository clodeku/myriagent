// 實機資料副本（realcopy.ps1）：串流進行中，使用者平常的動作各要等多久。
// 切到各種大小的對話（點下到內容出現、到畫面送出）、在輸入框打字、滾輪捲動、開選單、切儀表板，各記畫面送出的時間、長工作、最慢的輸入事件。
// --steady 40：最後另外 40 秒每 200 毫秒向宿主要一次對話內容（主程式平穩地配置記憶體，像使用中的 app），印出兩段的起訖時刻，對照 dotnet-trace 收的回收紀錄。
// 用法：node realcopy-interact.mjs <埠> [--no-stream] [--tabs 8] [--steady 秒]
import { chromium } from 'playwright';

const argv = process.argv.slice(2);
const port = argv.find((a) => /^\d+$/.test(a)) || '9555';
const stream = !argv.includes('--no-stream');
const ti = argv.indexOf('--tabs');
const tabCount = ti >= 0 ? Number(argv[ti + 1]) : 8;
const si = argv.indexOf('--steady');
const steady = si >= 0 ? Number(argv[si + 1]) : 0;
const clock = () => new Date().toTimeString().slice(0, 8);
const t0 = clock();
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
let page = null;
for (const c of browser.contexts()) for (const p of c.pages()) if (p.url().includes('myriagent.local/index.html')) page = p;
if (!page) throw new Error('找不到 app 的頁面');
const cdp = await page.context().newCDPSession(page);
await cdp.send('Emulation.setDeviceMetricsOverride', { width: 3072, height: 1656, deviceScaleFactor: 1.25, mobile: false });
await sleep(1500);
await page.evaluate(() => {
  window.__ij = { lt: [], ev: [] };
  new PerformanceObserver((l) => { for (const e of l.getEntries()) window.__ij.lt.push({ t: e.startTime, d: e.duration }); }).observe({ type: 'longtask' });
  new PerformanceObserver((l) => { for (const e of l.getEntries()) window.__ij.ev.push({ t: e.startTime, d: e.duration, n: e.name, p: e.processingEnd - e.processingStart, w: e.processingStart - e.startTime }); }).observe({ type: 'event', durationThreshold: 16 });
});
const shown = await page.evaluate(() => [...document.querySelectorAll('section.conv[data-conv]')].filter((s) => !s.hidden && s.offsetParent !== null).map((s) => s.dataset.conv));
if (stream) await page.evaluate((ids) => {
  const send = (data) => window.chrome.webview.dispatchEvent(new MessageEvent('message', { data }));
  let tick = 0; const run = Date.now().toString(36);
  window.__ijStream = setInterval(() => {
    tick++;
    ids.forEach((id, k) => {
      const t = tick + k * 7, cyc = t % 60, n = Math.floor(t / 60);
      if (cyc < 40) {
        let html = ''; for (let p = 0; p <= cyc / 4; p++) html += '<p>' + '這是串流中的回覆文字，'.repeat(8) + p + '</p>';
        send({ type: 'item', conversationId: id, item: { id: id + '-' + run + '-a' + n, seq: 9e15 + t, kind: 'Assistant', status: cyc === 39 ? 'Done' : 'Running', time: Date.now(), html } });
      }
      if (cyc === 40 || cyc === 55) send({ type: 'item', conversationId: id, item: { id: id + '-' + run + '-t' + n, seq: 9e15 + t, kind: 'Tool', status: cyc === 55 ? 'Done' : 'Running', time: Date.now(), toolKind: 'bash', toolName: '執行指令', title: 'dotnet test #' + n, detail: 'command: dotnet test', output: cyc === 55 ? 'ok\n'.repeat(400) : null } });
    });
  }, 50);
}, shown);
const now = () => page.evaluate(() => performance.now());
async function act(name, fn, settle = 500) {
  const t0 = await now(); await fn();
  const painted = await page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(() => r(performance.now())))));
  await sleep(settle);
  const { lt, ev } = await page.evaluate((a) => ({ lt: window.__ij.lt.filter((x) => x.t >= a), ev: window.__ij.ev.filter((x) => x.t >= a) }), t0);
  const w = ev.length ? ev.reduce((a, b) => (b.d > a.d ? b : a)) : null;
  console.log(`${name.padEnd(34)} 到畫面 ${String(Math.round(painted - t0)).padStart(6)} ms  長工作 ${lt.length} 最長 ${Math.round(Math.max(0, ...lt.map((x) => x.d)))}  ${w ? `最慢事件 ${w.n} ${Math.round(w.d)}（等 ${Math.round(w.w)}、處理 ${Math.round(w.p)}）` : ''}`);
}
// 分頁：每個窗格取沒看過的，點下去等「載入中」消失、有項目
const tabs = await page.evaluate(() => [...document.querySelectorAll('.tab[data-key]')].filter((t) => t.offsetParent !== null).map((t) => ({ id: t.dataset.key, title: (t.textContent || '').trim().slice(0, 14) })));
const want = (process.env.MYRIAGENT_IJ_IDS || '').split(',').filter(Boolean);
const pick = want.length ? want.map((w) => tabs.find((t) => t.id.startsWith(w))).filter(Boolean) : tabs.filter((t) => !shown.includes(t.id)).slice(0, tabCount);
console.log('看得到的', shown.map((x) => x.slice(0, 8)).join(' '), '｜分頁', tabs.length, '｜要切', pick.map((x) => x.id.slice(0, 8)).join(' '));
const ready = (id) => page.waitForFunction((i) => { const s = document.querySelector(`section.conv[data-conv="${i}"]`); return !!s && !s.hidden && !!s.querySelector('.items .it'); }, id, { timeout: 60000, polling: 'raf' });
for (const t of pick) {
  const sel = `.tab[data-key="${t.id}"]`;
  await act(`切到 ${t.id.slice(0, 8)}（第一次）`, async () => { await page.evaluate((s) => document.querySelector(s).scrollIntoView({ block: 'nearest' }), sel); await page.click(sel, { timeout: 8000 }); await ready(t.id); });
}
for (const t of pick.slice(0, 3).reverse()) {
  const sel = `.tab[data-key="${t.id}"]`;
  await act(`切到 ${t.id.slice(0, 8)}（再切回來）`, async () => { await page.evaluate((s) => document.querySelector(s).scrollIntoView({ block: 'nearest' }), sel); await page.click(sel, { timeout: 8000 }); await ready(t.id); });
}
const ta = page.locator('section.conv:not([hidden]) textarea').filter({ visible: true }).first();
await act('打字 25 字', async () => { await ta.click(); await page.keyboard.type('測試打字abcdefg一二三四五六七八九十甲', { delay: 40 }); });
await act('刪掉', async () => { for (let i = 0; i < 25; i++) await page.keyboard.press('Backspace', { delay: 10 }); });
const box = await page.evaluate(() => { const s = [...document.querySelectorAll('section.conv[data-conv] .scroller')].find((x) => x.offsetParent !== null); const r = s.getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y + r.height / 2 }; });
await act('滾輪往上 20 格', async () => { await page.mouse.move(box.x, box.y); for (let i = 0; i < 20; i++) { await page.mouse.wheel(0, -240); await sleep(30); } });
await act('滾輪往下 30 格', async () => { for (let i = 0; i < 30; i++) { await page.mouse.wheel(0, 240); await sleep(30); } });
await act('切到儀表板', async () => { await page.click('#viewSwitch .seg-btn[data-view="dash"], #viewSwitch .seg-btn[data-view="dashboard"]'); }, 1000);
await act('切回對話', async () => { await page.click('#viewSwitch .seg-btn[data-view="chat"]'); }, 1000);
if (stream) await page.evaluate(() => clearInterval(window.__ijStream));
if (steady) {
  const t1 = clock();
  await page.evaluate(async ([ids, s]) => {
    const end = performance.now() + s * 1000;
    for (let k = 0; performance.now() < end; k++) { window.chrome.webview.postMessage({ cmd: 'open', conversationId: ids[k % ids.length] }); await new Promise((r) => setTimeout(r, 200)); }
  }, [shown, steady]);
  console.log(`開大對話 --from ${t0} --to ${t1}`);
  console.log(`平穩 --from ${t1} --to ${clock()}`);
}
await browser.close().catch(() => {});
process.exit(0);
