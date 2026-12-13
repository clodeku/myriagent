// 圖片檢視器（燈箱）開大圖時的顯示記憶體與流暢度量測（2026-12-13 使用者回報：手機版放大預覽圖片時常會讓手機上的程式直接當掉，要滑掉重開）。
// 假 hub 的對話有一則帶兩張大圖的回覆（真的 PNG，預設 3840×2160：4K 螢幕的截圖）。以手機的尺寸（390×844、裝置像素比 3、觸控）或桌面
// （1440×900、裝置像素比 1.5、滑鼠）開燈箱，照使用者的操作走一遍：打開（符合視窗）→ 放大 → 放到最大 → 平移 → 回到符合視窗 → 關閉。每一步記：
//   - Chrome 的 memory-infra 傾印裡各程序的顯示記憶體（渲染程序的 cc/、GPU 程序的 gpu/ 與 skia/；合成圖層的磚與貼圖都在這裡），單位 MB；
//   - 圖片元素自己的排版大小（CSS 像素）與它有沒有被升成合成圖層（LayerTree）——合成圖層的磚＝排版大小 × 裝置像素比²× 4 位元組；
//   - 手勢期間影格之間的間隔（CPU 以 CDP 降速，預設 4 倍）。
// 這是 Chrome 的數字：iPhone 的 WebKit 配置合成圖層的方式不同、沒有磚的記憶體預算（超過就被系統結束），只能當成「同一個做法在另一個引擎上的量級」。
// 用法：node lightbox-mem.mjs [--device phone|desktop] [--w 3840] [--h 2160] [--dpr 3] [--cpu 4] [--json] [--shots <資料夾>]
//   前後比較：MYRIAGENT_PROBE_HUB_WEB、MYRIAGENT_PROBE_HUB_WWWROOT 指到 git archive 出來的舊版 src/Myriagent/Web 與 src/MyriagentHub/wwwroot
import { chromium } from 'playwright';
import zlib from 'node:zlib';
import path from 'node:path';
import fs from 'node:fs';
import * as HP from './hub-page.mjs';
import * as LF from './live-fixtures.mjs';

const args = process.argv.slice(2);
const num = (name, def) => { const i = args.indexOf(name); return i >= 0 ? Number(args[i + 1]) : def; };
const str = (name, def) => { const i = args.indexOf(name); return i >= 0 ? args[i + 1] : def; };
const DEVICE = str('--device', 'phone');
const W = num('--w', 3840), H = num('--h', 2160);
const DPR = num('--dpr', DEVICE === 'phone' ? 3 : 1.5);
const CPU = num('--cpu', 4);
const JSON_OUT = args.includes('--json');
const SHOTS = str('--shots', ''); // 每一步存一張截圖的資料夾（看放大後清不清楚）
const NOW = Date.UTC(2026, 11, 13, 2, 0, 0);
const id = LF.CONV.idle;
const { sleep, until } = HP;

/** 真的 PNG（RGB、不壓縮濾波）：棋盤格加漸層，放大後看得出是哪裡（live-probe.mjs 的 hubMobileLightboxLight 也用） */
export function png(w, h) {
  const stride = 1 + w * 3;
  const raw = Buffer.alloc(stride * h);
  for (let y = 0; y < h; y++) {
    const o = y * stride;
    for (let x = 0; x < w; x++) {
      const i = o + 1 + x * 3;
      const cell = ((x >> 6) + (y >> 6)) & 1;
      raw[i] = cell ? 47 : 222; raw[i + 1] = (x * 255 / w) | 0; raw[i + 2] = (y * 255 / h) | 0;
    }
  }
  const chunk = (type, data) => {
    const len = Buffer.alloc(4); len.writeUInt32BE(data.length);
    const body = Buffer.concat([Buffer.from(type, 'ascii'), data]);
    const crc = Buffer.alloc(4); crc.writeUInt32BE(zlib.crc32(body) >>> 0);
    return Buffer.concat([len, body, crc]);
  };
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(w, 0); ihdr.writeUInt32BE(h, 4); ihdr[8] = 8; ihdr[9] = 2;
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', ihdr), chunk('IDAT', zlib.deflateSync(raw, { level: 1 })), chunk('IEND', Buffer.alloc(0))]);
}

/** memory-infra 的一次傾印（一段追蹤只要一次，所以這段追蹤裡的傾印事件都是它）：每個程序裡各配置器的大小，只算葉節點（上層節點的大小是下層的合計），依前兩層的名稱合計成 MB */
function summarize(events, ok, procNames) {
  const out = {};
  for (const e of events) {
    if (!ok || e.ph !== 'v' || !e.args || !e.args.dumps || !e.args.dumps.allocators) continue;
    const al = e.args.dumps.allocators;
    const names = Object.keys(al);
    const parents = new Set();
    for (const n of names) { let k = n.lastIndexOf('/'); while (k > 0) { parents.add(n.slice(0, k)); k = n.lastIndexOf('/', k - 1); } }
    const proc = procNames.get(e.pid) || 'pid' + e.pid;
    for (const n of names) {
      if (parents.has(n)) continue;
      const a = al[n].attrs && al[n].attrs.size;
      if (!a) continue;
      const top = n.split('/')[0];
      if (!['cc', 'gpu', 'skia'].includes(top)) continue;
      const key = proc + ':' + n.split('/').slice(0, 2).join('/');
      out[key] = (out[key] || 0) + parseInt(a.value, 16);
    }
  }
  const mb = {};
  let total = 0;
  for (const [k, v] of Object.entries(out)) { total += v; if (v >= 1 << 20) mb[k] = Math.round(v / 1048576); }
  // gpu/shared_images 與 cc 的磚是同一塊記憶體的兩邊，合計會重複算：比較時看 GPU 程序的 gpu/ 那幾列
  return { mb, sumMb: Math.round(total / 1048576), dumped: !!ok && Object.keys(out).length > 0 };
}

async function main() {
  if (SHOTS) fs.mkdirSync(SHOTS, { recursive: true });
  const big = png(W, H);
  const second = png(1600, 1200);
  const browser = await chromium.launch({ channel: 'chrome', headless: true });
  const pages = HP.createPages(browser, { now: NOW });
  const phone = DEVICE === 'phone';
  const items = [
    { id: 'u1', kind: 'User', status: 'Done', time: NOW - 60000, seq: 1, html: '<p>截圖給我看</p>', attachments: [] },
    { id: 'a1', kind: 'Assistant', status: 'Done', time: NOW - 30000, seq: 2, html: '<p>兩張截圖：</p>',
      media: [{ url: '/m/big', kind: 'image', name: '截圖 ' + W + '×' + H + '.png' }, { url: '/m/second', kind: 'image', name: '第二張.png' }] },
  ];
  const layout = { panes: [{ id: 'p1', tabs: [id], active: id }], focusedPane: 'p1', sidebarCollapsed: true, view: 'chat' };
  const app = await pages.openHub('lightbox-mem', {
    vp: phone ? { w: 390, h: 844 } : { w: 1440, h: 900 }, hasTouch: phone, dpr: DPR,
    init: (ready) => LF.liveBrowserInit(NOW, { mode: ready && ready.mode, layout }),
    hub: (hub) => { hub.onCmd('open', (cmd) => ({ push: [LF.conversationMessage(NOW, cmd.conversationId, '大圖', { items, hasMore: false, composer: { queue: [], queueMore: 0 } })] })); },
    media: (p) => (p === '/m/big' || p === '/m/second'
      ? { status: 200, headers: { 'Content-Type': 'image/png', 'Cache-Control': 'private, max-age=3600' }, body: p === '/m/big' ? big : second } : null),
  });
  await HP.waitLive(app);
  const { page } = app;
  const thumb = '.conv[data-conv="' + id + '"] .it[data-id="a1"] .mimg';
  await until(() => page.evaluate((s) => { const i = document.querySelector(s + ' img') || document.querySelector(s); return !!i && (i.tagName !== 'IMG' || (i.complete && i.naturalWidth > 0)); }, thumb), 15000);
  await sleep(1500);

  const cdp = await app.context.newCDPSession(page);
  const bcdp = await browser.newBrowserCDPSession();
  await cdp.send('LayerTree.enable');
  let layers = [];
  cdp.on('LayerTree.layerTreeDidChange', (e) => { if (e.layers) layers = e.layers; });
  await cdp.send('Emulation.setCPUThrottlingRate', { rate: CPU });

  const steps = [];
  /** 圖片元素：排版大小、畫面上的大小、標示的倍率、有沒有自己的合成圖層（與那一層的大小） */
  const imgState = async () => {
    const dom = await page.evaluate(() => {
      const img = document.querySelector('.lb:not(.leaving) .lb-img');
      if (!img) return null;
      const r = img.getBoundingClientRect();
      return { box: img.offsetWidth + '×' + img.offsetHeight, shown: Math.round(r.width) + '×' + Math.round(r.height), label: document.querySelector('.lb .lb-zoom').textContent,
        willChange: getComputedStyle(img).willChange };
    });
    if (!dom) return null;
    let layer = null;
    try {
      const { root } = await cdp.send('DOM.getDocument', { depth: 0 });
      const { nodeId } = await cdp.send('DOM.querySelector', { nodeId: root.nodeId, selector: '.lb .lb-img' });
      const { node } = await cdp.send('DOM.describeNode', { nodeId });
      const l = layers.find((x) => x.backendNodeId === node.backendNodeId);
      if (l) layer = Math.round(l.width) + '×' + Math.round(l.height);
    } catch { /* 沒有就是沒有 */ }
    return Object.assign(dom, { layer, layerMb: layer ? Math.round(layer.split('×').reduce((a, b) => a * b, 1) * DPR * DPR * 4 / 1048576) : 0 });
  };
  const mark = async (name, frames) => {
    await sleep(900);
    const img = await imgState();
    if (SHOTS) await page.screenshot({ path: path.join(SHOTS, String(steps.length).padStart(2, '0') + '.png') }).catch(() => {});
    // 每一步各錄一段追蹤、只要一次傾印（同一段追蹤裡連續要好幾次，後面的會要不到）
    await bcdp.send('Tracing.start', { transferMode: 'ReturnAsStream', traceConfig: { includedCategories: ['disabled-by-default-memory-infra'], excludedCategories: ['*'], memoryDumpConfig: { triggers: [] } } });
    let d = null;
    for (let i = 0; i < 6; i++) {
      await sleep(400); // 剛開始追蹤時各程序的傾印還沒準備好
      d = await bcdp.send('Tracing.requestMemoryDump', { levelOfDetail: 'detailed' }).catch((e) => ({ success: false, error: String(e) }));
      if (d && d.success) break;
    }
    const done = new Promise((resolve) => bcdp.once('Tracing.tracingComplete', resolve));
    await bcdp.send('Tracing.end');
    const { stream } = await done;
    let text = '';
    for (;;) { const r = await bcdp.send('IO.read', { handle: stream, size: 1 << 20 }); text += r.base64Encoded ? Buffer.from(r.data, 'base64').toString('utf8') : r.data; if (r.eof) break; }
    await bcdp.send('IO.close', { handle: stream });
    const parsed = JSON.parse(text);
    const events = Array.isArray(parsed) ? parsed : parsed.traceEvents;
    const procNames = new Map();
    for (const e of events) if (e.ph === 'M' && e.name === 'process_name' && e.args && e.args.name) procNames.set(e.pid, e.args.name);
    steps.push(Object.assign({ step: name, img, frames: frames || null }, summarize(events, !!(d && d.success), procNames)));
  };
  /** 手勢期間影格之間的間隔 */
  const meter = async (fn) => {
    await page.evaluate(() => { const m = window.__lbm = { gaps: [], last: 0, stop: false }; const tick = (t) => { if (m.last) m.gaps.push(t - m.last); m.last = t; if (!m.stop) requestAnimationFrame(tick); }; requestAnimationFrame(tick); });
    await fn();
    return page.evaluate(() => { const m = window.__lbm; m.stop = true; const g = m.gaps; if (!g.length) return null; const s = [...g].sort((a, b) => a - b);
      return { frames: g.length, avg: Math.round(g.reduce((a, b) => a + b, 0) / g.length), p95: Math.round(s[Math.floor(s.length * 0.95)]), max: Math.round(s[s.length - 1]), over50: g.filter((x) => x > 50).length }; });
  };
  const touch = (type, pts) => cdp.send('Input.dispatchTouchEvent', { type, touchPoints: pts.map((p) => ({ x: p.x, y: p.y, id: p.id })) });
  const stage = () => page.evaluate(() => { const r = document.querySelector('.lb .lb-stage').getBoundingClientRect(); return { x: r.left, y: r.top, w: r.width, h: r.height }; });
  const pinch = async (c, from, to, n = 24) => {
    const at = (d) => [{ x: c.x - d / 2, y: c.y, id: 0 }, { x: c.x + d / 2, y: c.y, id: 1 }];
    await touch('touchStart', at(from).slice(0, 1));
    await touch('touchStart', at(from));
    for (let i = 1; i <= n; i++) { await touch('touchMove', at(from + (to - from) * i / n)); await sleep(16); }
    await touch('touchEnd', []);
  };
  const drag = async (p, dx, dy, n = 24) => {
    await touch('touchStart', [{ x: p.x, y: p.y, id: 0 }]);
    for (let i = 1; i <= n; i++) { await touch('touchMove', [{ x: p.x + dx * i / n, y: p.y + dy * i / n, id: 0 }]); await sleep(16); }
    await touch('touchEnd', []);
  };

  await mark('對話（還沒開）');
  if (phone) await page.tap(thumb); else await page.click(thumb);
  await until(() => page.evaluate(() => { const i = document.querySelector('.lb .lb-img'); return !!i && i.naturalWidth > 0 && i.style.visibility !== 'hidden' && !i.getAnimations().length; }), 20000);
  await mark('打開（符合視窗）');
  const st = await stage();
  const c = { x: st.x + st.w / 2, y: st.y + st.h / 2 };
  if (phone) {
    await mark('放大約 4 倍', await meter(() => pinch(c, 60, 240)));
    await mark('放到最大', await meter(async () => { await pinch(c, 40, 320); await sleep(60); await pinch(c, 40, 320); await sleep(60); await pinch(c, 40, 320); }));
    await mark('平移', await meter(async () => { await drag(c, -150, -220); await sleep(40); await drag(c, 140, 200); await sleep(40); await drag(c, -160, 120); }));
    await mark('捏回符合視窗', await meter(async () => { await pinch(c, 320, 30); await sleep(60); await pinch(c, 320, 30); await sleep(60); await pinch(c, 320, 30); }));
    await mark('拖一下沒放掉（拖曳關閉放回）', await meter(() => drag(c, 20, 50, 12)));
  } else {
    const wheel = async (dy, n) => { await page.mouse.move(c.x, c.y); for (let i = 0; i < n; i++) { await page.mouse.wheel(0, dy); await sleep(16); } };
    const mdrag = async (dx, dy, n = 24) => { await page.mouse.move(c.x, c.y); await page.mouse.down(); for (let i = 1; i <= n; i++) { await page.mouse.move(c.x + dx * i / n, c.y + dy * i / n); await sleep(16); } await page.mouse.up(); };
    await mark('放大到約 100%', await meter(() => wheel(-100, 6)));
    await mark('放到最大', await meter(() => wheel(-100, 20)));
    await mark('平移', await meter(async () => { await mdrag(-300, -200); await mdrag(280, 180); await mdrag(-200, 120); }));
    await mark('縮回符合視窗', await meter(() => wheel(100, 30)));
  }
  await page.keyboard.press('Escape');
  await until(() => page.evaluate(() => !document.querySelector('.lb')), 3000);
  await mark('關閉之後');

  await cdp.send('Emulation.setCPUThrottlingRate', { rate: 1 });
  const errors = HP.unexpectedErrors(app).map((e) => e.text).slice(0, 5);
  await HP.closePage(app);
  await browser.close();

  const rows = steps;
  if (JSON_OUT) { console.log(JSON.stringify({ web: HP.WEB, device: DEVICE, image: W + '×' + H, dpr: DPR, cpu: CPU, rows, errors }, null, 1)); return; }
  console.log('網頁：' + HP.WEB);
  console.log('裝置：' + DEVICE + '、圖片 ' + W + '×' + H + '、裝置像素比 ' + DPR + '、CPU 降速 ' + CPU + ' 倍');
  for (const r of rows) {
    const gpu = Object.entries(r.mb).filter(([k]) => /^GPU Process:/.test(k)).reduce((a, [, v]) => a + v, 0);
    const cc = Object.entries(r.mb).filter(([k]) => /^Renderer:cc\//.test(k)).reduce((a, [, v]) => a + v, 0);
    console.log('\n■ ' + r.step);
    console.log(r.dumped ? '  顯示記憶體：GPU 程序 ' + gpu + ' MB、渲染程序 cc ' + cc + ' MB' : '  顯示記憶體：這一步沒有傾印到');
    if (r.img) console.log('  圖片元素：排版 ' + r.img.box + '、畫面上 ' + r.img.shown + '（' + r.img.label + '）、will-change ' + r.img.willChange
      + '、合成圖層 ' + (r.img.layer ? r.img.layer + '（整層都畫的話 ' + r.img.layerMb + ' MB）' : '沒有'));
    if (r.frames) console.log('  影格：' + r.frames.frames + ' 格、平均 ' + r.frames.avg + ' ms、95% ' + r.frames.p95 + ' ms、最長 ' + r.frames.max + ' ms、超過 50 ms 的 ' + r.frames.over50 + ' 格');
    console.log('  明細：' + JSON.stringify(r.mb));
  }
  if (errors.length) console.log('\n頁面錯誤：' + JSON.stringify(errors));
}

if (process.argv[1] && process.argv[1].split(/[/\\]/).pop() === 'lightbox-mem.mjs') main().catch((e) => { console.error(e); process.exit(1); });
