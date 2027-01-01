// 手機按「＋新對話」（Web/newwait.js、liverules.js 的「開新對話的等待」；2026-12-28 使用者回報「手機點選+新對話無法正常開啟新對話」）。
// live-probe.mjs 以 ctx 呼叫（Chrome）；引擎和 iPhone 一樣的 WebKit 以 `node newconv-webkit.mjs` 跑同一份。
// 看的是：按得到（44px、有字）、平常按下就開而且不閃；重新連線中、連線其實已經死掉、頁面被凍結過、被拒、一直沒回應時都有說明、
// 會自動補送或可以再試一次，而且不管按幾次、補送幾次都只開一個分頁。
import * as LF from './live-fixtures.mjs';

const IDLE = LF.CONV.idle;
const layoutOf = (tabs, active) => ({ panes: [{ id: 'p1', tabs, active }], focusedPane: 'p1', sidebarCollapsed: true, view: 'chat' });

/** 頁面上看得到的東西：分頁（草稿的 id 前 8 碼）、窗格上的說明、焦點在不在對話的輸入框 */
const readState = () => {
  const vis = (e) => !!e && e.getClientRects().length > 0;
  const w = document.querySelector('.new-wait');
  const btn = (f) => { const b = w && w.querySelector('[data-field="' + f + '"]'); return vis(b) ? Math.round(b.getBoundingClientRect().height) : 0; };
  const conv = [...document.querySelectorAll('#workspace section.conv')].find(vis);
  return {
    tabs: [...document.querySelectorAll('#workspace .tab')].map((t) => t.dataset.key), active: (document.querySelector('#workspace .tab.active') || { dataset: {} }).dataset.key || null, conv: conv ? conv.dataset.conv : null,
    wait: w ? { title: w.querySelector('.new-wait-title').textContent, text: w.querySelector('.new-wait-text').textContent, retry: btn('newWaitRetry'), cancel: btn('newWaitCancel'), covers: (() => { const r = w.getBoundingClientRect(); const e = document.elementFromPoint(r.x + r.width / 2, r.y + 12); return !!e && w.contains(e); })() } : null,
    typing: !!document.activeElement && document.activeElement.tagName === 'TEXTAREA',
    drawer: (() => { const s = document.querySelector('.sidebar'); const r = s && s.getBoundingClientRect(); return !!r && r.right > 40 && getComputedStyle(s).visibility !== 'hidden'; })(),
  };
};

export async function runNewConversation(ctx) {
  const { H, HP, NOW, check, shot, sleep, until, userAgent, tag = '' } = ctx;
  const nm = (s) => s + tag;
  let drafts = 0;

  /** 開一頁；reply(cmd, draft)＝伺服器怎麼回 newConversation（預設馬上回草稿） */
  const open = async (name, o = {}) => {
    const app = await H.openHub(nm('mobile-new-' + name), {
      vp: { w: 390, h: 844 }, hasTouch: true, dpr: 3, userAgent,
      init: (r) => LF.liveBrowserInit(NOW, Object.assign({ mode: r && r.mode, layout: o.layout || layoutOf([IDLE], IDLE) }, o.init)),
      hub: (hub) => {
        hub.onCmd('open', (cmd) => (o.onOpen && o.onOpen(cmd)) || { push: [LF.conversationMessage(NOW, cmd.conversationId, '整理報表', { header: {} })] });
        hub.onCmd('newConversation', (cmd) => {
          const draft = LF.draftMessage(NOW, LF.draftId(100 + (++drafts)), { paneId: cmd.paneId, deviceId: cmd.deviceId || null });
          return o.reply ? o.reply(cmd, draft) : { push: [draft] };
        });
      },
    });
    await HP.waitLive(app);
    return app;
  };
  const st = (app) => app.page.evaluate(readState);
  const sent = (app) => app.hub.cmds('newConversation').length;
  const waitFor = (app, ok, ms) => until(async () => { const s = await st(app); return ok(s) ? s : null; }, ms, 60);
  const draftTabs = (s) => s.tabs.filter((k) => k !== IDLE);
  const opened = (s) => !s.wait && draftTabs(s).length === 1 && s.active === draftTabs(s)[0] && s.conv === s.active;
  const showDrawer = async (app) => { await app.page.tap('#btnSidebar'); await waitFor(app, (s) => s.drawer, 2000); await sleep(350); };
  /** 手機最常用的那一顆：抽屜裡「對話」標題列的「＋ 新對話」 */
  const plus = async (app) => { await showDrawer(app); await app.page.tap('.sb-new'); };
  const done = async (app, name, ok, detail) => { const errors = HP.unexpectedErrors(app); check(nm(name), ok && errors.length === 0, Object.assign({ errors }, detail)); await HP.closePage(app); };

  // 一、連線正常：按得到、按了就開、不閃說明；四個入口都一樣
  const normal = async () => {
    const app = await open('normal');
    await app.page.evaluate(() => { window.__waits = 0; new MutationObserver((l) => { for (const m of l) for (const n of m.addedNodes) if (n.classList && n.classList.contains('new-wait')) window.__waits++; }).observe(document.body, { childList: true, subtree: true }); });
    await showDrawer(app);
    const size = (sel) => app.page.evaluate((x) => { const e = [...document.querySelectorAll(x)].find((b) => b.getClientRects().length); if (!e) return null; const r = e.getBoundingClientRect(); const s = e.querySelector('.sb-new-text'); return { w: Math.round(r.width), h: Math.round(r.height), text: s && s.getClientRects().length ? s.textContent : '', inside: r.right <= innerWidth && r.left >= 0 }; }, sel);
    const btn = await size('.sb-new');
    await shot(app, nm('hub-mobile-new-drawer'));
    await app.page.tap('.sb-new');
    const one = await waitFor(app, (s) => opened(s) && !s.drawer, 3000);
    const strip = await size('.strip-new');
    await app.page.tap('.strip-new');
    const two = await waitFor(app, (s) => draftTabs(s).length === 2, 3000);
    const waits = await app.page.evaluate(() => window.__waits);
    await done(app, 'hubMobileNewConversation', !!btn && btn.h >= 44 && btn.w >= 80 && btn.text === '新對話' && btn.inside && !!one && !!strip && strip.w >= 40 && strip.h >= 32 && !!two && sent(app) === 2 && waits === 0, { btn, one, strip, two, sent: sent(app), waits });
  };
  const empty = async () => {
    const app = await open('empty', { layout: layoutOf([], null) });
    await app.page.locator('.pane-empty .btn').first().tap();
    const s = await waitFor(app, opened, 3000);
    await done(app, 'hubMobileNewConversationEmpty', !!s && sent(app) === 1, { s, now: await st(app), sent: sent(app) });
  };

  // 有好幾台電腦在線：先選電腦（框在手機上放得下、按得到），選了就開
  const pick = async () => {
    const devices = LF.liveDevices(NOW).map((d) => (d.id === LF.DEVICE.offline ? Object.assign({}, d, { online: true }) : d));
    const accounts = LF.liveAccounts(NOW).map((a) => Object.assign({}, a, { devices: a.devices.map((c) => (c.deviceId === LF.DEVICE.offline ? Object.assign({}, c, { online: true }) : c)) }));
    const app = await open('pick', { layout: layoutOf([], null), init: { devices, accounts } });
    await plus(app);
    await until(() => app.page.evaluate(() => !!document.querySelector('.dlg-pick-dev [data-field="pickDevice"]')), 2500);
    await sleep(500); // 等抽屜收合、對話框進場
    const btns = await app.page.evaluate(() => [...document.querySelectorAll('.dlg-pick-dev [data-field="pickDevice"]')].map((b) => {
      const r = b.getBoundingClientRect();
      const e = document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2);
      return { h: Math.round(r.height), ok: r.left >= 0 && r.right <= innerWidth && r.bottom <= innerHeight && !!e && b.contains(e) };
    }));
    await shot(app, nm('hub-mobile-new-pick'));
    const before = sent(app);
    await app.page.locator('.dlg-pick-dev [data-field="pickDevice"]').first().tap();
    const s = await waitFor(app, opened, 3000);
    await done(app, 'hubMobileNewConversationPickDevice', btns.length === 2 && btns.every((b) => b.ok && b.h >= 44) && before === 0 && !!s && sent(app) === 1, { btns, before, s, sent: sent(app) });
  };

  // 二、正在重新連線時按（換網路、剛從背景回來）：說明連上之後會自動打開；再按一次不多開；連回來補送一次
  const reconnecting = async () => {
    const app = await open('reconnecting');
    await app.page.locator('#workspace textarea').first().tap();
    app.hub.hangNext(99);
    app.hub.drop();
    await sleep(400);
    await plus(app);
    const wait = await waitFor(app, (s) => s.wait && s.wait.text && !s.drawer, 3000);
    await shot(app, nm('hub-mobile-new-offline'));
    await plus(app);
    const again = await waitFor(app, (s) => !s.drawer, 2000);
    const before = sent(app);
    app.hub.releaseHung();
    const s = await waitFor(app, opened, 9000);
    await sleep(500);
    await done(app, 'hubMobileNewConversationReconnect', !!wait && /連上之後會自動打開/.test(wait.wait.text) && wait.wait.covers && !wait.wait.retry && wait.wait.cancel >= 44 && !wait.typing && !!again && before === 0 && !!s && sent(app) === 1 && draftTabs(await st(app)).length === 1,
      { wait, again, before, s, sent: sent(app), now: await st(app) });
  };

  // 三、頁面以為連著、其實已經死了（沒有 close 事件）：4 秒說連線慢並確認連線，5 秒沒回應就重連、補送
  const dead = async () => {
    const app = await open('dead');
    app.hub.mute(app.hub.connections.at(-1));
    await plus(app);
    const t0 = Date.now();
    const quick = await waitFor(app, (s) => s.wait, 1500);
    const slow = await waitFor(app, (s) => s.wait && /有點慢/.test(s.wait.text), 6000);
    const s = await waitFor(app, opened, 15000);
    const ms = Date.now() - t0;
    await sleep(400);
    await done(app, 'hubMobileNewConversationDeadSocket', !!quick && !!slow && !!s && ms < 14000 && app.hub.connections.length === 2 && draftTabs(await st(app)).length === 1, { quick, slow, s, ms, connections: app.hub.connections.length, now: await st(app) });
  };

  // 四、頁面被凍結過（手機切到別的 app 一陣子）：回到前景馬上重連，不必等確認；這時按也開得起來
  const frozen = async () => {
    const app = await open('frozen');
    await HP.setHidden(app, true);
    app.hub.mute(app.hub.connections.at(-1));
    await HP.advanceClock(app, 90000);
    const t0 = Date.now();
    await HP.setHidden(app, false);
    await plus(app);
    const s = await waitFor(app, opened, 9000);
    const second = app.hub.connections[1];
    await done(app, 'hubMobileNewConversationFrozen', !!s && !!second && second.openedAt - t0 < 2500 && sent(app) >= 1, { s, now: await st(app), reconnectMs: second ? second.openedAt - t0 : null, sent: sent(app) });
  };

  // 等的時候打開側欄選別的對話：不蓋住它，連回來也不再跳出新對話
  const leave = async () => {
    const app = await open('leave');
    app.hub.hangNext(99);
    app.hub.drop();
    await sleep(300);
    await plus(app);
    const wait = await waitFor(app, (s) => s.wait && !s.drawer, 2500);
    await showDrawer(app);
    await app.page.locator('.sidebar .crow').filter({ hasText: 'Codex' }).first().tap();
    const other = await waitFor(app, (s) => !s.wait && s.active && s.active !== IDLE, 2500);
    app.hub.releaseHung();
    await until(() => app.hub.connections.at(-1).handshakeAt || null, 8000);
    await sleep(900);
    const end = await st(app);
    await done(app, 'hubMobileNewConversationLeave', !!wait && !!other && sent(app) === 0 && !end.wait && end.active === other.active && end.tabs.length === 2, { wait, other, end, sent: sent(app) });
  };

  // 打到一半的草稿、斷線、又按「＋」，連回來時伺服器已經沒有那份草稿（重啟過、斷線超過兩分鐘）：草稿重建、字還在，按的新對話也照開
  const draftText = async () => {
    const gone = new Set();
    const app = await open('draft-text', { onOpen: (cmd) => (gone.has(cmd.conversationId) ? { push: [{ type: 'conversationClosed', conversationId: cmd.conversationId }] } : null) });
    await plus(app);
    const first = await waitFor(app, opened, 3000);
    gone.add(first.active);
    await app.page.locator('#workspace section.conv:visible .cinput').first().fill('打到一半的字');
    app.hub.hangNext(99);
    app.hub.drop();
    await sleep(400);
    await plus(app);
    const wait = await waitFor(app, (s) => s.wait && !s.drawer, 3000);
    app.hub.releaseHung();
    const s = await waitFor(app, (x) => !x.wait && draftTabs(x).length === 2 && !draftTabs(x).includes(first.active), 9000);
    const texts = () => app.page.evaluate(() => [...document.querySelectorAll('#workspace section.conv .cinput')].map((t) => t.value).filter(Boolean));
    const kept = await until(async () => { const t = await texts(); return t.length ? t : null; }, 2000);
    await done(app, 'hubMobileNewConversationDraftKept', !!wait && !!s && JSON.stringify(kept) === JSON.stringify(['打到一半的字']) && sent(app) === 3, { first, wait, s, now: await st(app), kept, texts: await texts(), sent: sent(app) });
  };

  // 送出第一則時斷線、再按「＋」：連回來時草稿換成正式對話（replacedBy），不能順便把等著的新對話取消掉
  const swapKept = async () => {
    const real = LF.convId(60);
    const swapped = new Set();
    const app = await open('swap-kept', { onOpen: (cmd) => (swapped.has(cmd.conversationId) ? { push: [{ type: 'conversationClosed', conversationId: cmd.conversationId, replacedBy: real }] } : null) });
    await plus(app);
    const first = await waitFor(app, opened, 3000);
    swapped.add(first.active);
    app.hub.hangNext(99);
    app.hub.drop();
    await sleep(400);
    await plus(app);
    const wait = await waitFor(app, (s) => s.wait && !s.drawer, 3000);
    app.hub.releaseHung();
    const s = await waitFor(app, (x) => !x.wait && x.tabs.includes(real) && draftTabs(x).length === 2 && !x.tabs.includes(first.active), 9000);
    await sleep(400);
    const end = await st(app);
    const closes = app.hub.cmds('close').map((c) => c.cmd.conversationId);
    await done(app, 'hubMobileNewConversationSwapKept', !!wait && !!s && !end.wait && end.tabs.length === 3 && end.tabs.includes(real) && end.active !== first.active && closes.length === 0 && sent(app) === 2, { first, wait, s, end, closes, sent: sent(app) });
  };

  // 五、伺服器不接受：說原因、可以再試一次
  const rejected = async () => {
    const app = await open('rejected');
    app.hub.rejectNext('newConversation', 'not_available', 1);
    await plus(app);
    const fail = await waitFor(app, (s) => s.wait && s.wait.retry, 2500);
    const settled = await waitFor(app, (s) => s.wait && s.wait.covers && !s.drawer, 2000);
    await shot(app, nm('hub-mobile-new-failed'));
    await app.page.tap('[data-field="newWaitRetry"]');
    const s = await waitFor(app, opened, 3000);
    await done(app, 'hubMobileNewConversationRejected', !!fail && fail.wait.title === '沒有開成新對話' && /沒有可以用的帳戶/.test(fail.wait.text) && fail.wait.retry >= 44 && !!settled && !!s && sent(app) === 2, { fail, settled, s, sent: sent(app) });
  };

  // 六、收下了卻一直沒回來：算失敗、可以再試；兩份都晚到也只開一個，多的請伺服器關掉。取消之後晚到的也關掉
  const noReply = async () => {
    const held = [];
    const app = await open('noreply', { reply: (cmd, draft) => { held.push(draft); return { push: [] }; } });
    await plus(app);
    await waitFor(app, (s) => s.wait, 2000);
    await HP.advanceClock(app, 5000);
    await sleep(900); // 確認連線（假伺服器有回應：連線是好的）
    await HP.advanceClock(app, 16000);
    const fail = await waitFor(app, (s) => s.wait && s.wait.retry, 3000);
    await app.page.tap('[data-field="newWaitRetry"]');
    await until(() => held.length === 2 || null, 2000);
    for (const d of held) app.hub.push(d);
    const s = await waitFor(app, opened, 3000);
    const closes = await until(() => { const c = app.hub.cmds('close').map((x) => x.cmd.conversationId); return c.length ? c : null; }, 2000);
    const ids = held.map((d) => d.conversationId);
    // 取消
    await app.page.tap('.strip-new');
    const wait2 = await waitFor(app, (x) => x.wait && x.wait.cancel, 2000);
    await app.page.tap('[data-field="newWaitCancel"]');
    const gone = await waitFor(app, (x) => !x.wait, 1500);
    await until(() => held.length === 3 || null, 2000);
    app.hub.push(held[2]);
    const closed3 = await until(() => app.hub.cmds('close').some((x) => x.cmd.conversationId === held[2].conversationId) || null, 2000);
    await sleep(300);
    const end = await st(app);
    await done(app, 'hubMobileNewConversationNoReply', !!fail && /一直沒有回應/.test(fail.wait.text) && !!s && !!closes && closes.length === 1 && ids.slice(0, 2).includes(closes[0]) && closes[0] !== s.active
      && !!wait2 && !!gone && gone.active === s.active && !!closed3 && draftTabs(end).length === 1 && app.hub.connections.length === 1, { fail, s, closes, ids, wait2, gone, closed3, end, connections: app.hub.connections.length });
  };

  const all = { normal, empty, pick, reconnecting, dead, frozen, leave, draftText, swapKept, rejected, noReply };
  await Promise.all(Object.entries(all).map(([k, f]) => f().catch((e) => check(nm('hubMobileNewConversation:' + k), false, { error: String(e.stack || e).slice(0, 600) }))));
}

export const NEW_CONVERSATION_CHECKS = ['hubMobileNewConversation', 'hubMobileNewConversationEmpty', 'hubMobileNewConversationPickDevice', 'hubMobileNewConversationReconnect', 'hubMobileNewConversationDeadSocket', 'hubMobileNewConversationFrozen', 'hubMobileNewConversationLeave', 'hubMobileNewConversationDraftKept', 'hubMobileNewConversationSwapKept', 'hubMobileNewConversationRejected', 'hubMobileNewConversationNoReply'];
