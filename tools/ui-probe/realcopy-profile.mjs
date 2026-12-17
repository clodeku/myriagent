// 實機資料副本（realcopy.ps1）：串流時網頁的 JS 花在哪些函式（2026-12-17，找每一批更新都要走過全部項目的程式）。
// 用法：node realcopy-profile.mjs <埠> [暖機秒數 10] [剖析秒數 15] [--ids a,b,c（對話 id 前 8 碼；預設看得到的對話）] [--top 40] [--long 段數]
// --long：每則回覆前面先有這麼多段已經寫完的內容（每 5 段一個程式碼框），模擬很長的回覆還在串流（只有最後幾段在變）
// 串流的形狀同 realcopy-stream.mjs（每 50 ms 一段越來越長的回覆、每 3 秒一個工具），暖機之後以 CDP 的 Profiler 取樣（200 µs），
// 列自身時間最多的函式（名稱、檔案:行）與各檔案的合計；結束時停下串流。
import { chromium } from 'playwright';

const argv = process.argv.slice(2);
const opt = (name) => { const i = argv.indexOf(name); if (i < 0) return null; const v = argv[i + 1]; argv.splice(i, 2); return v; };
const idsArg = opt('--ids');
const top = Number(opt('--top') || 40);
const long = Number(opt('--long') || 0);
const [port = '9561', warm = '10', secs = '15'] = argv;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
let page = null;
for (const c of browser.contexts()) for (const p of c.pages()) if (p.url().includes('myriagent.local/index.html')) page = p;
if (!page) throw new Error('找不到 app 的頁面');
const cdp = await page.context().newCDPSession(page);
{
  const m = /^(\d+)x(\d+)@([\d.]+)$/.exec(process.env.MYRIAGENT_GROWTH_VIEWPORT || '3072x1656@1.25');
  if (m) await cdp.send('Emulation.setDeviceMetricsOverride', { width: +m[1], height: +m[2], deviceScaleFactor: +m[3], mobile: false });
}
const ids = idsArg ? idsArg.split(',') : await page.evaluate(() => [...document.querySelectorAll('section.conv[data-conv]')].filter((s) => !s.hidden && s.offsetParent !== null).map((s) => s.dataset.conv));
const full = await page.evaluate((short) => short.map((x) => { const s = [...document.querySelectorAll('section.conv[data-conv]')].find((e) => e.dataset.conv.startsWith(x)); return s ? s.dataset.conv : null; }).filter(Boolean), ids);
const counts = await page.evaluate((ids) => ids.map((id) => { const s = document.querySelector('section.conv[data-conv="' + id + '"]'); return s ? s.querySelectorAll('.items > .it').length : 0; }), full);
console.log('streaming into', full.map((x, i) => x.slice(0, 8) + '(' + counts[i] + ')').join(' '));

await page.evaluate(({ ids, long }) => {
  const wv = window.chrome && window.chrome.webview;
  const send = (data) => wv.dispatchEvent(new MessageEvent('message', { data }));
  let head = '';
  for (let p = 0; p < long; p++) {
    head += '<p>前面已經寫完的段落 ' + p + '：' + '這是很長的回覆裡已經完成的文字，'.repeat(6) + '<code>x' + p + '</code>。</p>' + String.fromCharCode(10);
    if (p % 5 === 4) head += '<pre><code class="language-js">function f' + p + '() {' + String.fromCharCode(10) + '  return ' + p + ';' + String.fromCharCode(10) + '}</code></pre>' + String.fromCharCode(10);
  }
  let tick = 0;
  const run = Date.now().toString(36);
  window.__profStream = setInterval(() => {
    tick++;
    ids.forEach((id, k) => {
      const t = tick + k * 7, cyc = t % 60, n = Math.floor(t / 60);
      if (cyc < 40) {
        let html = head;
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
}, { ids: full, long });

await sleep(Number(warm) * 1000);
await cdp.send('Profiler.enable');
await cdp.send('Profiler.setSamplingInterval', { interval: 200 });
await cdp.send('Profiler.start');
await sleep(Number(secs) * 1000);
const { profile } = await cdp.send('Profiler.stop');
await page.evaluate(() => clearInterval(window.__profStream));

// 自身時間：每個樣本算給它所在的節點；時間差依 timeDeltas
const byId = new Map(profile.nodes.map((n) => [n.id, n]));
const self = new Map();
for (let i = 0; i < profile.samples.length; i++) {
  const dt = (profile.timeDeltas[i + 1] ?? profile.timeDeltas[i] ?? 0) / 1000;
  self.set(profile.samples[i], (self.get(profile.samples[i]) || 0) + dt);
}
const total = (profile.endTime - profile.startTime) / 1000;
const fn = new Map(), file = new Map();
for (const [id, ms] of self) {
  const cf = byId.get(id).callFrame;
  const f = (cf.url || '').split('/').pop() || '(' + (cf.functionName || 'program') + ')';
  const key = (cf.functionName || '(anonymous)') + '  ' + f + ':' + (cf.lineNumber + 1);
  fn.set(key, (fn.get(key) || 0) + ms);
  file.set(f, (file.get(f) || 0) + ms);
}
const per = (ms) => (ms / (total / 1000)).toFixed(1).padStart(7) + ' ms/s';
console.log('profile', (total / 1000).toFixed(1) + ' s');
console.log('— 各檔案（自身時間）');
for (const [k, ms] of [...file].sort((a, b) => b[1] - a[1]).slice(0, 20)) console.log(per(ms), ' ', k);
console.log('— 函式（自身時間）');
for (const [k, ms] of [...fn].sort((a, b) => b[1] - a[1]).slice(0, top)) console.log(per(ms), ' ', k);
// 含呼叫的函式（總時間）：每個樣本往上走到根，路上的每個函式各算一次
const parent = new Map();
for (const n of profile.nodes) for (const c of n.children || []) parent.set(c, n.id);
const keyOf = (id) => { const cf = byId.get(id).callFrame; return (cf.functionName || '(anonymous)') + '  ' + ((cf.url || '').split('/').pop() || '-') + ':' + (cf.lineNumber + 1); };
const inc = new Map();
for (const [id, ms] of self) {
  const seen = new Set();
  for (let x = id; x !== undefined; x = parent.get(x)) {
    const cf = byId.get(x).callFrame;
    if (!cf.url) continue; // (root)、(program)、原生
    const k = keyOf(x);
    if (seen.has(k)) continue;
    seen.add(k);
    inc.set(k, (inc.get(k) || 0) + ms);
  }
}
console.log('— 函式（含呼叫的總時間）');
for (const [k, ms] of [...inc].sort((a, b) => b[1] - a[1]).slice(0, top)) console.log(per(ms), ' ', k);
await browser.close().catch(() => {});
process.exit(0);
