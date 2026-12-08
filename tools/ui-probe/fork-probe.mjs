// 延伸成新對話（2026-10-25；web-protocol 的 forkConversation、workspace.forkConversation、items.js 的 noticeKind fork）的情境：
// probe.mjs 匯入，--fork 只跑它，完整執行時也跑。
// 檢查名稱 fork*：標頭「⋯」選單的「延伸成新對話」（草稿沒有）、送出的記號、回覆到了才在原對話的窗格開新分頁（緊接在原對話的分頁後面、作用中，
// 窗格數不變；2026-12-08 起，以前是旁邊另開窗格）、新對話的提示（分支圖示、同 cliUpdate 的框）、側欄右鍵選單也有（原對話沒開著時放在聚焦窗格
// 作用中的分頁後面）、宿主失敗時不留空分頁、等回覆的期間原對話被拖到別的窗格就跟過去。
// 截圖 fork-*.png

function menuTexts() {
  const m = document.querySelector('.menu');
  return m ? Array.from(m.querySelectorAll('.menu-item')).map((b) => b.textContent) : null;
}

/** 各窗格（依畫面順序）：分頁的順序、看得到的那個、是不是聚焦的 */
function panesState() {
  return Array.from(document.querySelectorAll('.ws > .pane')).map((p) => {
    const tabs = Array.from(p.querySelectorAll('.tabs > .tab')).map((t) => t.dataset.key);
    const shown = Array.from(p.querySelectorAll('.pane-body > .conv')).find((c) => !c.hidden);
    return { id: p.dataset.pane, focused: p.classList.contains('focused'), tabs, shown: shown ? shown.dataset.conv : null };
  });
}

/** 假宿主最新延伸出來的對話 id（f 開頭），比 known 多出來的那一個 */
function newForkId(host, known) {
  const ids = Object.keys(host.data).filter((k) => /^f\d+$/.test(k) && !known.includes(k));
  return ids.length ? ids[ids.length - 1] : null;
}

export async function runFork(ctx, vp) {
  const { openApp, closeApp, check, until, settle, outFile } = ctx;
  const sel = '.conv[data-conv="c1"]';
  const moreBtn = (id) => `.conv[data-conv="${id}"] .ch-top button[title="更多動作"], .conv[data-conv="${id}"] .ch-top [aria-label="更多動作"]`;

  // 一個窗格、兩個分頁（c1 作用中）：延伸出來的要插在 c1 與 c2 之間
  const app = await openApp('fork', { vp, layout: { panes: [{ id: 'p1', tabs: ['c1', 'c2'], active: 'c1' }], focusedPane: 'p1', sidebarCollapsed: false, view: 'chat' } });
  const { page, host } = app;
  await page.waitForSelector(`${sel}:not(.loading) .items`, { state: 'attached', timeout: 8000 });

  // 標頭「⋯」選單有「延伸成新對話」
  await page.click(moreBtn('c1'));
  const items = await until(() => page.evaluate(menuTexts), 2000);
  check('forkMenuEntry', !!items && items.some((t) => t.includes('延伸成新對話')), items);
  await settle(page, 200);
  await page.screenshot({ path: outFile('fork-menu-dark.png') });
  // 新的分頁一加上 fx-tab-in 就記下來（一般新分頁的進場；播完會拿掉 class）
  await page.evaluate(() => {
    window.__forkTabFx = [];
    new MutationObserver((recs) => {
      for (const r of recs) {
        const el = r.target;
        if (el.classList && el.classList.contains('tab') && el.classList.contains('fx-tab-in')) window.__forkTabFx.push(el.dataset.key);
      }
    }).observe(document.body, { attributes: true, attributeFilter: ['class'], subtree: true });
  });
  const before0 = await page.evaluate(panesState);
  await page.locator('.menu .menu-item', { hasText: '延伸成新對話' }).click();

  // 送出的指令帶網頁自訂的記號；回覆到了才在原對話的窗格開新分頁（原對話的分頁後面）、切到它，不另開窗格（只有一個窗格時不標聚焦，聚焦在下面兩個窗格的情境看）
  const sent = await until(() => host.last('forkConversation'), 2000);
  check('forkCommandSent', !!sent && sent.conversationId === 'c1' && typeof sent.paneId === 'string' && sent.paneId.startsWith('fork-'), sent);
  const forkId = await until(() => newForkId(host, []), 2000);
  await page.waitForSelector(`.conv[data-conv="${forkId}"]:not(.loading) .items`, { state: 'attached', timeout: 8000 });
  await settle(page, 300);
  const panes = await page.evaluate(panesState);
  check('forkOpensAsTab', before0.length === 1 && panes.length === 1 && panes[0].shown === forkId
    && JSON.stringify(panes[0].tabs) === JSON.stringify(['c1', forkId, 'c2']), { before0, panes });
  const tabFx = await page.evaluate(() => window.__forkTabFx);
  check('forkTabSlidesIn', Array.isArray(tabFx) && tabFx.includes(forkId), tabFx);
  // 第十批：延伸出來的對話標頭寫「延伸自「原對話」」，點了開啟原對話
  const origin = await until(() => page.evaluate((id) => {
    const b = document.querySelector(`.conv[data-conv="${id}"] .ch-origin`);
    return b && !b.hidden ? { text: b.textContent, kind: b.dataset.kind, disabled: b.disabled } : null;
  }, forkId), 2000);
  check('forkOriginChip', !!origin && origin.kind === 'fork' && !origin.disabled && origin.text === '延伸自「修正登入流程卡住並補上單元測試」', origin);

  // 新對話的開頭說明：noticeKind fork（分支圖示、同 cliUpdate 的框）
  const note = await page.evaluate((id) => {
    const n = document.querySelector(`.conv[data-conv="${id}"] .it-notice.forked`);
    if (!n) return null;
    const cs = getComputedStyle(n);
    return { text: n.textContent, icon: !!n.querySelector('.note-icwrap svg'), border: cs.borderTopStyle, lastChild: n === n.parentElement.lastElementChild };
  }, forkId);
  check('forkNoticeStyled', !!note && note.icon && /延伸出來的新對話/.test(note.text) && note.border !== 'none', note);
  const title = await page.evaluate((id) => { const t = document.querySelector(`.conv[data-conv="${id}"] .ch-title`); return t ? t.textContent : null; }, forkId);
  check('forkTitle', !!title && title.endsWith('（延伸）'), title);
  await page.screenshot({ path: outFile('fork-tab-dark.png') });

  // 側欄右鍵選單也有；延伸沒開著的對話（c4）：放在聚焦的窗格、作用中的分頁（剛延伸的那個）後面
  const row = page.locator('.crow', { hasText: '產生三張儀表板示意圖' }).first();
  await row.click({ button: 'right' });
  const rowItems = await until(() => page.evaluate(menuTexts), 2000);
  check('forkSidebarMenuEntry', !!rowItems && rowItems.some((t) => t.includes('延伸成新對話')), rowItems);
  await page.locator('.menu .menu-item', { hasText: '延伸成新對話' }).click();
  const sideFork = await until(() => newForkId(host, [forkId]), 2000);
  await page.waitForSelector(`.conv[data-conv="${sideFork}"]:not(.loading) .items`, { state: 'attached', timeout: 8000 });
  await settle(page, 300);
  const sidePanes = await page.evaluate(panesState);
  check('forkSidebarNotOpen', sidePanes.length === 1 && sidePanes[0].shown === sideFork
    && JSON.stringify(sidePanes[0].tabs) === JSON.stringify(['c1', forkId, sideFork, 'c2']), sidePanes);

  // 宿主失敗（只送 toast）：不留空分頁
  host.opts.forkFail = true;
  await page.click('.ws > .pane[data-pane="p1"] .tabs > .tab[data-key="c1"]');
  await page.waitForSelector(`${sel}:not([hidden]) .ch-top`, { timeout: 4000 });
  const before = await page.evaluate(panesState);
  await page.click(moreBtn('c1'));
  await until(() => page.evaluate(menuTexts), 2000);
  await page.locator('.menu .menu-item', { hasText: '延伸成新對話' }).click();
  await until(() => host.received.filter((m) => m.cmd === 'forkConversation').length >= 3 ? true : null, 2000);
  await settle(page, 400);
  const after = await page.evaluate(panesState);
  const toast = await page.evaluate(() => Array.from(document.querySelectorAll('.toast')).map((t) => t.textContent).join(' | '));
  check('forkFailNoEmptyTab', JSON.stringify(after) === JSON.stringify(before) && /延伸失敗/.test(toast), { before, after, toast });
  host.opts.forkFail = false;

  // 草稿沒有這一項
  await page.click('.ws > .pane[data-pane="p1"] .strip-actions button[title^="在這個窗格開新對話"]');
  const draftId = await until(() => {
    const ids = Object.keys(host.data).filter((k) => /^d\d+$/.test(k));
    return ids.length ? ids[ids.length - 1] : null;
  }, 2000);
  await page.waitForSelector(`.conv[data-conv="${draftId}"]:not(.loading)`, { state: 'attached', timeout: 8000 });
  await page.click(moreBtn(draftId));
  const draftItems = await until(() => page.evaluate(menuTexts), 2000);
  check('forkNotForDraft', !!draftItems && !draftItems.some((t) => t.includes('延伸成新對話')), draftItems);
  await page.keyboard.press('Escape');
  await closeApp(app);

  // 兩個窗格：延伸 c1 之後、回覆到之前把 c1 拖到右邊的窗格——新分頁跟著放在右邊窗格的 c1 後面
  const two = { panes: [{ id: 'p1', tabs: ['c1', 'c2'], active: 'c1' }, { id: 'p2', tabs: ['c3'], active: 'c3' }], focusedPane: 'p1', sidebarCollapsed: true, view: 'chat' };
  const app2 = await openApp('fork-move', { vp, layout: two });
  const p2 = app2.page;
  await p2.waitForSelector(`${sel}:not(.loading) .items`, { state: 'attached', timeout: 8000 });
  app2.host.opts.forkDelay = 800;
  await p2.click(moreBtn('c1'));
  await until(() => p2.evaluate(menuTexts), 2000);
  await p2.locator('.menu .menu-item', { hasText: '延伸成新對話' }).click();
  await until(() => app2.host.last('forkConversation'), 2000);
  await p2.evaluate(async () => { const ws = await import(new URL('workspace.js', location.href).href); ws.moveTab('c1', 'p2', 1); });
  const movedFork = await until(() => newForkId(app2.host, []), 2000);
  await p2.waitForSelector(`.conv[data-conv="${movedFork}"]:not(.loading) .items`, { state: 'attached', timeout: 8000 });
  await settle(p2, 300);
  const movedPanes = await p2.evaluate(panesState);
  const right = movedPanes.find((p) => p.id === 'p2');
  check('forkFollowsMovedSource', movedPanes.length === 2 && !!right && right.focused && right.shown === movedFork
    && JSON.stringify(right.tabs) === JSON.stringify(['c3', 'c1', movedFork]), movedPanes);
  await closeApp(app2);
}
