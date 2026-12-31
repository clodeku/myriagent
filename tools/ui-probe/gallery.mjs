// 各頁面的截圖（改樣式時前後比較用）：node probe.mjs --scenario gallery.mjs --only 1440
// 以窗格很多的版面（4K 螢幕、150% 縮放：2560×1400、裝置像素比 1.5；9 個窗格、分頁放左側、電腦狀態面板開著）拍對話、儀表板、排程與幾個對話框，
// 深淺色各一張；動畫停在同一個時間點，兩版的圖可以直接疊著看。輸出 out*/gallery/（MYRIAGENT_PROBE_OUT 各給一個名稱）。
// MYRIAGENT_GALLERY_ONLY=<名稱,名稱>：只拍這幾張（many、chat、hover、dash、add、sched、timed）；MYRIAGENT_GALLERY_CSS=<檔案>：多疊一段 CSS（試做法）；
// MYRIAGENT_PROBE_ENGINE=webkit：以 Mac 版的引擎拍
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { pumpSetup, devices, SELF } from './monitor-probe.mjs';
import { syncStatus } from './sync-settings.mjs';
import { MANY_PANES, MANY_SHOWN, MANY_HIDDEN, manySetup } from './perf-probe.mjs';
import { makeSchedules } from './schedules-probe.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

export async function run(ctx) {
  const { openApp, closeApp, check, NOW } = ctx;
  const dir = path.join(HERE, process.env.MYRIAGENT_PROBE_OUT ? 'out-' + process.env.MYRIAGENT_PROBE_OUT : 'out', 'gallery');
  fs.mkdirSync(dir, { recursive: true });
  const only = String(process.env.MYRIAGENT_GALLERY_ONLY || '').split(',').filter(Boolean);
  const css = process.env.MYRIAGENT_GALLERY_CSS ? fs.readFileSync(process.env.MYRIAGENT_GALLERY_CSS, 'utf8') : null;
  const vp = { w: 2560, h: 1400 };
  const remote = { mode: 'desktop', deviceId: SELF, devices: devices(NOW), sync: syncStatus(NOW, 'online') };
  const names = [];
  // 動畫停在同一個時間點、轉場跑完：前後兩版只差樣式
  const freeze = async (page) => {
    await page.evaluate(() => new Promise((res) => requestAnimationFrame(() => requestAnimationFrame(res))));
    await page.evaluate(() => { for (const a of document.getAnimations()) { if (a instanceof CSSTransition) a.finish(); else { a.pause(); a.currentTime = 700; } } });
  };
  const both = async (page, name) => {
    for (const theme of ['dark', 'light']) {
      // 和 theme.js 的 applyTheme 一樣兩個一起設（只設 data-theme 時核取方塊、捲軸還是原本的深淺）
      await page.evaluate((t) => { const r = document.documentElement; r.dataset.theme = t; r.style.colorScheme = t; }, theme);
      await freeze(page);
      const f = `${name}-${theme}.png`;
      await page.screenshot({ path: path.join(dir, f), animations: 'allow' });
      names.push(f);
    }
  };
  const shoot = async (name, o, prepare) => {
    if (only.length && !only.includes(name)) return;
    const app = await openApp('gallery-' + name, Object.assign({ vp, dsf: 1.5, remote }, o));
    if (css) await app.page.addStyleTag({ content: css });
    await sleep(2500);
    if (prepare) await prepare(app.page, app.host);
    await both(app.page, name);
    await closeApp(app);
  };
  const pump = pumpSetup({ paired: true });
  const many = manySetup([...MANY_SHOWN, ...MANY_HIDDEN]);
  const setup = (host) => { many(host); pump(host); };
  await Promise.all([
    shoot('many', { layout: MANY_PANES, hostSetup: setup }),
    shoot('chat', { vp: { w: 1700, h: 1100 }, layout: { panes: [{ id: 'p1', tabs: ['c1', 'c4', 'c7'], active: 'c1' }], focusedPane: 'p1', sidebarCollapsed: false, view: 'chat', monitor: 'open' }, hostSetup: pump }),
    // 滑鼠在側欄第三列：「更多」排進標題後面、狀態圖示留在原地
    shoot('hover', { vp: { w: 1100, h: 900 }, layout: { panes: [{ id: 'p1', tabs: ['c1'], active: 'c1' }], focusedPane: 'p1', sidebarCollapsed: false, view: 'chat', monitor: 'closed' } },
      (page) => page.hover('.sb-list .crow >> nth=2')),
    shoot('add', { vp: { w: 1100, h: 900 }, layout: { panes: [{ id: 'p1', tabs: ['c1'], active: 'c1' }], focusedPane: 'p1', sidebarCollapsed: false, view: 'dashboard', monitor: 'closed' } },
      async (page) => { await page.click('.acard-add'); await page.waitForSelector('.dlg-add'); await sleep(400); }),
    shoot('timed', { vp: { w: 1100, h: 900 }, schedules: makeSchedules(), layout: { panes: [{ id: 'p1', tabs: ['c1'], active: 'c1' }], focusedPane: 'p1', sidebarCollapsed: false, view: 'schedules', monitor: 'closed' } },
      async (page) => { await page.click('.sch-head button:has-text("新增定時訊息")'); await page.waitForSelector('.sch-form'); await sleep(400); }),
    shoot('dash', { layout: Object.assign({}, MANY_PANES, { view: 'dashboard' }), hostSetup: setup }),
    shoot('sched', { vp: { w: 1700, h: 1100 }, schedules: makeSchedules(), layout: { panes: [{ id: 'p1', tabs: ['c1'], active: 'c1' }], focusedPane: 'p1', sidebarCollapsed: false, view: 'schedules', monitor: 'closed' } }),
  ]);
  check('gallery', names.length > 0, names);
}
