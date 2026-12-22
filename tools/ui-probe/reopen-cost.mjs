// 瀏覽器版重新連線之後，分頁多久才看到最新的內容（2026-12-22 調查「手機的分頁卡住不動」時寫的）：
// 版面裡 N 個分頁，斷線重連之後網頁重送 open，2 秒後使用者切到最後一個分頁（先前載入過）——量它等多久、全部的回覆花多久。
// 結果（同一次調查；60 個分頁、每頁 300 KB、8 Mbps、CPU 降速 4 倍）：以前每個分頁都重送 open，要等 16.6 秒；只送看得到的之後見 README。
// 假 hub 照伺服器的規則回（BrowserHubFilter 的權杖桶 50 個、每秒補 20；同樣的 open 還在等就不重複記；最多 128 個在等；
// 送出佇列超過 1 MB 就先不讀下一個；依到達順序），再以 --kbps 模擬網路的速度。
// 用法：node reopen-cost.mjs [--tabs 60] [--kbps 8000] [--kb 300] [--cpu 4]
//   和舊版網頁比：MYRIAGENT_PROBE_HUB_WEB、MYRIAGENT_PROBE_HUB_WWWROOT 指到 git archive 出來的 src/Myriagent/Web 與 src/MyriagentHub/wwwroot
import { chromium } from 'playwright';
import * as HP from './hub-page.mjs';
import * as LF from './live-fixtures.mjs';

const args = process.argv.slice(2);
const opt = (name, def) => { const i = args.indexOf(name); return i >= 0 ? Number(args[i + 1]) : def; };
const TABS = opt('--tabs', 60);
const KBPS = opt('--kbps', 8000);
const KB = opt('--kb', 300);
const CPU = opt('--cpu', 4);
const NOW = Date.UTC(2026, 11, 22, 2, 0, 0);
const ids = Array.from({ length: TABS }, (_, k) => LF.convId(1000 + k));
const target = ids[TABS - 1];
const layout = { panes: [{ id: 'p1', tabs: ids, active: ids[0] }], focusedPane: 'p1', sidebarCollapsed: true, view: 'chat' };

const rows = ids.map((id, k) => Object.assign({}, LF.liveList(NOW)[0], { id, title: '分頁 ' + k, running: false, waiting: false }));

// 一頁：80 則一般的回覆，合計約 KB
const para = '<p>這是一段用來量測的回覆內容，長度和一般的回覆差不多。</p>';
const perItem = Math.max(1, Math.round((KB * 1024) / 80 / Buffer.byteLength(para)));
const pageItems = (() => {
  const base = LF.liveItems(NOW).find((x) => x.kind === 'assistant') || LF.liveItems(NOW)[0];
  return Array.from({ length: 80 }, (_, k) => Object.assign({}, base, { id: 'it' + String(k).padStart(4, '0'), seq: k + 1, html: para.repeat(perItem) }));
})();

/** 伺服器對一條連線的 open 佇列與送出佇列 */
class Model {
  constructor(hub) { this.hub = hub; this.tokens = 50; this.at = Date.now(); this.reset(null); this.limited = 0; setInterval(() => this.pump(), 20).unref(); }

  reset(conn) { this.conn = conn; this.pending = []; this.outbox = []; this.outBytes = 0; this.busyUntil = 0; }

  take() {
    const now = Date.now();
    this.tokens = Math.min(50, this.tokens + (now - this.at) * 0.02);
    this.at = now;
    if (this.tokens < 1) { this.limited++; return false; }
    this.tokens--;
    return true;
  }

  open(cmd, conn) {
    if (!this.take()) return { error: 'rate_limited' };
    if (conn !== this.conn) this.reset(conn);
    const id = cmd.conversationId;
    if (this.pending.includes(id)) return { push: [] };
    if (this.pending.length >= 128) return { error: 'rate_limited' };
    this.pending.push(id);
    return { push: [] };
  }

  pump() {
    if (!this.conn || !this.conn.open) return;
    while (this.pending.length && this.outBytes <= 1024 * 1024) {
      const id = this.pending.shift();
      const msg = LF.conversationMessage(NOW, id, '分頁 ' + ids.indexOf(id), { items: pageItems, hasMore: true, composer: { queue: [], queueMore: 0 } });
      this.outbox.push(msg);
      this.outBytes += KB * 1024;
    }
    const now = Date.now();
    while (this.outbox.length && now >= this.busyUntil) {
      const msg = this.outbox.shift();
      this.outBytes -= KB * 1024;
      this.hub.sendMsg(this.conn, msg);
      this.busyUntil = Math.max(now, this.busyUntil) + (KB * 8 * 1000) / KBPS;
    }
  }
}

const browser = await chromium.launch({ channel: 'chrome', headless: true });
const H = HP.createPages(browser, {});
let model;
const app = await H.openHub('reopen-cost', {
  vp: { w: 390, h: 844 }, hasTouch: true, lightMessages: true,
  init: (ready) => LF.liveBrowserInit(NOW, { mode: ready && ready.mode, layout, conversations: rows }),
  hub: (hub) => { model = new Model(hub); hub.onCmd('open', (cmd, arg, conn) => model.open(cmd, conn)); },
});
await HP.waitLive(app);
const at = (type, from) => app.page.evaluate(([t, f]) => window.__probeMsgs.filter((x) => x.at >= f && x.msg.type === t).map((x) => [x.at, x.msg.conversationId]), [type, from]);
const loaded = async () => new Set((await at('conversation', 0)).map((x) => x[1])).size;
await HP.until(async () => (await loaded() >= TABS || (await loaded() > 0 && model.pending.length + model.outbox.length === 0) ? true : null), 90000, 200);
// 目標分頁先載入過（切過去再切回來）：重連之後它是「載入過、畫面是斷線之前的」
const click = (id) => app.page.evaluate((x) => document.querySelector('.tab[data-key="' + x + '"]').click(), id);
await click(target);
await HP.until(async () => ((await at('conversation', 0)).some((x) => x[1] === target) ? true : null), 30000, 50);
await click(ids[0]);
const loadedAll = await loaded();
const cdp = await app.context.newCDPSession(app.page);
await cdp.send('Emulation.setCPUThrottlingRate', { rate: CPU });
await HP.sleep(3000);
model.limited = 0;
const opens0 = app.hub.cmds('open').length;
const inits0 = (await at('init', 0)).length;
const t0 = Date.now();
app.hub.drop();
await HP.until(async () => ((await at('init', t0)).length + inits0 > inits0 ? true : null), 20000, 50);
const tInit = (await at('init', t0))[0][0];
await HP.sleep(2000);
const tSwitch = Date.now();
await app.page.evaluate((id) => { const el = document.querySelector('.tab[data-key="' + id + '"]'); if (el) el.click(); window.__switched = !!el && el.classList.contains('active'); }, target);
const seen = await HP.until(async () => { const x = (await at('conversation', tInit)).find((c) => c[1] === target); return x ? x[0] : null; }, 60000, 50);
await HP.until(async () => (model.pending.length + model.outbox.length === 0 ? true : null), 60000, 200);
await HP.sleep(8000);
const after = await at('conversation', tInit);
console.log(JSON.stringify({ web: HP.WEB, tabs: TABS, kbps: KBPS, kb: KB, cpu: CPU, loadedFirst: loadedAll, switched: await app.page.evaluate(() => window.__switched),
  opens: app.hub.cmds('open').length - opens0, rateLimited: model.limited, targetWaitMs: seen ? seen - tSwitch : null, lastReplyMs: after.length ? Math.max(...after.map((x) => x[0])) - tInit : null,
  replies: after.length }));
await HP.closePage(app);
await browser.close();
process.exit(0);
