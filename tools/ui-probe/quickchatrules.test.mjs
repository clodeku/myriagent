// 臨時對話的純規則（src/Myriagent/Web/quickchatrules.js）：面板的位置與大小、朗讀的分段。
// 規則模組沒有 import，以 data: URL 匯入（同 tabdragrules.test.mjs）。
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const source = readFileSync(path.resolve(here, '..', '..', 'src', 'Myriagent', 'Web', 'quickchatrules.js'), 'utf8');
const Q = await import('data:text/javascript;base64,' + Buffer.from(source + '\n// quickchatrules.test\n', 'utf8').toString('base64'));

test('沒存過：靠右上角、寬 420、高為視窗的 70%、在頂端列下面', () => {
  const r = Q.panelRect(null, 1440, 900, 48);
  assert.deepEqual(r, { x: 1440 - 420 - 12, y: 52, w: 420, h: 630, full: false });
});

test('存下的照用、拉回視窗裡；太小的放大到最小尺寸', () => {
  assert.deepEqual(Q.panelRect({ x: 100, y: 200, w: 500, h: 500 }, 1440, 900, 48), { x: 100, y: 200, w: 500, h: 500, full: false });
  const out = Q.panelRect({ x: 5000, y: -50, w: 500, h: 500 }, 1440, 900, 48);
  assert.equal(out.x, 1440 - 500 - 12, '右邊超出拉回來');
  assert.equal(out.y, 48, '不蓋到頂端列');
  const small = Q.panelRect({ x: 100, y: 100, w: 10, h: 10 }, 1440, 900, 48);
  assert.equal(small.w, Q.QUICK_MIN_W);
  assert.equal(small.h, Q.QUICK_MIN_H);
  const big = Q.panelRect({ x: 0, y: 0, w: 5000, h: 5000 }, 1440, 900, 48);
  assert.ok(big.w <= 1440 - 24 && big.h <= 900 - 48 - 12, '不超過視窗');
});

test('視窗太小（手機）：鋪滿頂端列以下', () => {
  assert.deepEqual(Q.panelRect({ x: 10, y: 10, w: 400, h: 400 }, 360, 700, 48), { x: 0, y: 48, w: 360, h: 652, full: true });
});

test('自動朗讀：預設開，只有存了 0 才關', () => {
  assert.equal(Q.autoSpeakEnabled(null), true);
  assert.equal(Q.autoSpeakEnabled('1'), true);
  assert.equal(Q.autoSpeakEnabled('0'), false);
});

test('自動朗讀念這一輪最後的回答：最後一則使用者訊息之後、有文字的最後一則回覆', () => {
  const U = (id) => ({ id, kind: 'User', text: '問' });
  const A = (id, html = '<p>答</p>') => ({ id, kind: 'Assistant', html });
  const T = (id) => ({ id, kind: 'Tool' });
  assert.equal(Q.turnReplyId([U('u1'), A('a1'), T('t1'), A('a2'), T('t2')]), 'a2');
  assert.equal(Q.turnReplyId([U('u1'), A('a1'), U('u2'), T('t1')]), null, '這一輪沒有回覆，不念上一輪的');
  assert.equal(Q.turnReplyId([U('u1'), A('a1'), A('a2', '  ')]), 'a1', '空的不算');
  assert.equal(Q.turnReplyId([A('a0')]), 'a0');
  assert.equal(Q.turnReplyId([]), null);
  assert.equal(Q.turnReplyId(null), null);
});

test('朗讀的分段：照句子切、每段不超過上限、空白的丟掉', () => {
  const chunks = Q.speechChunks('第一句。第二句！\n\n第三句？', 160);
  assert.deepEqual(chunks, ['第一句。 第二句！ 第三句？']);
  const many = Q.speechChunks('甲。'.repeat(100), 20);
  assert.ok(many.length > 1 && many.every((c) => c.length <= 20));
  assert.equal(many.join('').replace(/ /g, ''), '甲。'.repeat(100));
  const long = Q.speechChunks('一，'.repeat(50) + '結束', 30);
  assert.ok(long.every((c) => c.length <= 30) && long.join('').includes('結束'));
  const noBreak = Q.speechChunks('字'.repeat(70), 30);
  assert.deepEqual(noBreak.map((c) => c.length), [30, 30, 10]);
  assert.deepEqual(Q.speechChunks('   \n  ', 30), []);
  assert.deepEqual(Q.speechChunks(null), []);
});

// ───── 同時開好幾個（2026-12-30） ─────

test('面板的記號：第一個不變，之後加編號', () => {
  assert.deepEqual([1, 2, 6].map(Q.dockToken), ['quick:dock', 'quick:dock:2', 'quick:dock:6']);
});

const hit = (a, b) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;

test('再開一個：排在開著的旁邊、不蓋住；沒有開著的照存下的位置', () => {
  const first = Q.nextPanelRect(null, [], 1920, 1000, 48);
  assert.deepEqual(first, Q.panelRect(null, 1920, 1000, 48));
  const open = [first];
  for (let i = 0; i < 3; i++) open.push(Q.nextPanelRect(null, open, 1920, 1000, 48));
  assert.equal(open.length, 4);
  for (let i = 0; i < open.length; i++) for (let j = i + 1; j < open.length; j++) assert.equal(hit(open[i], open[j]), false, i + '、' + j + ' 重疊');
  assert.ok(open.every((r) => r.x >= 12 && r.x + r.w <= 1920 - 12 && r.y === first.y && r.h === first.h), '同一排、同樣大小');
  // 存下的位置在中間：左右都放得下，先左邊
  const mid = Q.panelRect({ x: 700, y: 100, w: 420, h: 600 }, 1920, 1000, 48);
  assert.equal(Q.nextPanelRect({ x: 700, y: 100, w: 420, h: 600 }, [mid], 1920, 1000, 48).x, 700 - 420 - 12);
  assert.equal(Q.nextPanelRect({ x: 700, y: 100, w: 420, h: 600 }, [mid, { ...mid, x: 268 }], 1920, 1000, 48).x, 700 + 420 + 12);
});

test('旁邊放不下：往左下錯開，標題列不疊在一起、下緣不超出視窗', () => {
  const vw = 900, vh = 800;
  const open = [];
  for (let i = 0; i < Q.QUICK_MAX_PANELS; i++) open.push(Q.nextPanelRect(null, open, vw, vh, 48));
  for (let i = 0; i < open.length; i++) {
    assert.ok(open[i].y + open[i].h <= vh - 12 + 1 && open[i].h >= Q.QUICK_MIN_H && open[i].x >= 12, JSON.stringify(open[i]));
    for (let j = i + 1; j < open.length; j++) assert.ok(Math.abs(open[i].x - open[j].x) >= 20 || Math.abs(open[i].y - open[j].y) >= 20, i + '、' + j + ' 疊在同一個位置');
  }
});

test('手機：一律鋪滿', () => {
  assert.equal(Q.nextPanelRect(null, [{ x: 0, y: 48, w: 390, h: 700, full: true }], 390, 748, 48).full, true);
});

test('點通知要放進哪個面板：本來就開著的 > 最前面沒動過的新對話 > 另開 > 開滿了換掉最前面的', () => {
  const D = { id: 'd', draft: true, text: '' };
  const T = { id: 't', draft: true, text: '打到一半' };
  const K = { id: 'k', draft: false, text: '' };
  assert.deepEqual(Q.panelForConversation([D, K, T], 'k'), { index: 1, same: true });
  assert.deepEqual(Q.panelForConversation([D, K, T], 'x'), { index: 0, same: false });
  assert.deepEqual(Q.panelForConversation([K, T], 'x'), { index: -1, same: false });
  assert.deepEqual(Q.panelForConversation([K, T], 'x', 2), { index: 1, same: false });
  assert.deepEqual(Q.panelForConversation([], 'x'), { index: -1, same: false });
  assert.deepEqual(Q.panelForConversation(null, 'x'), { index: -1, same: false });
});

test('瀏覽器版移到獨立視窗帶過去的字：是那一則、一分鐘內才用', () => {
  const v = JSON.stringify({ id: 'a', text: '打到一半', at: 1000 });
  assert.equal(Q.handoffText(v, 'a', 2000), '打到一半');
  assert.equal(Q.handoffText(v, 'b', 2000), '');
  assert.equal(Q.handoffText(v, 'a', 1000 + Q.QUICK_HANDOFF_MS), '');
  assert.equal(Q.handoffText(v, 'a', 500), '');
  assert.equal(Q.handoffText('壞掉的', 'a', 2000), '');
  assert.equal(Q.handoffText(null, 'a', 2000), '');
});

// ───── 歷史（2026-12-20：保留最近 10 則，開面板時可以回顧與接續） ─────

test('歷史清單：新到舊、最多 keep 則、形狀不對與重複的丟掉', () => {
  const items = [
    { id: 'a', title: '舊的', updatedAt: 100, accountId: 'acc-1', provider: 'Claude' },
    { id: 'b', title: '新的', updatedAt: 300, accountId: null, provider: 'Codex', deviceId: 'd1', deviceName: '書房', deviceOnline: false },
    { id: 'c', title: '中間', updatedAt: 200 },
    { id: 'b', title: '重複的', updatedAt: 999 },
    null, 'x', { title: '沒有 id' }, { id: '', title: '空的 id' },
  ];
  const rows = Q.historyList(items);
  assert.deepEqual(rows.map((r) => r.id), ['b', 'c', 'a']);
  assert.deepEqual(rows[0], { id: 'b', title: '新的', updatedAt: 300, accountId: null, provider: 'Codex', deviceId: 'd1', deviceName: '書房', offline: true, status: null });
  assert.equal(rows[2].offline, false, '桌面的清單沒有 deviceOnline：不算離線');
  assert.deepEqual(Q.historyList(items, 2).map((r) => r.id), ['b', 'c']);
  assert.equal(Q.QUICK_KEEP, 10);
  const many = Array.from({ length: 15 }, (_, i) => ({ id: 'q' + i, title: 't', updatedAt: i }));
  assert.equal(Q.historyList(many).length, 10, '沒給 keep 就是 10 則');
  assert.equal(Q.historyList(many, 0).length, 10, '不合理的 keep 用預設');
  assert.deepEqual(Q.historyList(null), []);
  assert.deepEqual(Q.historyList({}), []);
  // 同時間的照原本的順序；updatedAt 不是數字的當成最舊
  assert.deepEqual(Q.historyList([{ id: 'x', updatedAt: 5 }, { id: 'y', updatedAt: 5 }, { id: 'z', updatedAt: 'no' }]).map((r) => r.id), ['x', 'y', 'z']);
});

test('歷史清單的狀態：等你回應 > 執行中 > 背景工作 > 有新的回覆', () => {
  const st = (o) => Q.historyList([{ id: 'a', title: 't', updatedAt: 1, ...o }])[0].status;
  assert.equal(st({}), null);
  assert.equal(st({ unread: true }), 'unread');
  assert.equal(st({ unread: true, background: true }), 'background');
  assert.equal(st({ background: true, running: true }), 'running');
  assert.equal(st({ running: true, waiting: true, unread: true }), 'waiting');
  assert.equal(st({ running: 'yes' }), null, '只認布林');
});

test('歷史清單的標題：第一則問的話；空的、太長的', () => {
  assert.equal(Q.historyTitle('  今天\n適合  穿什麼？ '), '今天 適合 穿什麼？');
  assert.equal(Q.historyTitle(''), '（沒有標題）');
  assert.equal(Q.historyTitle(null), '（沒有標題）');
  const long = Q.historyTitle('字'.repeat(200));
  assert.equal(long.length, Q.QUICK_TITLE_MAX);
  assert.ok(long.endsWith('…'));
  assert.equal(Q.historyTitle('字'.repeat(Q.QUICK_TITLE_MAX)).length, Q.QUICK_TITLE_MAX, '剛好不截');
});

test('歷史清單一列的說明：時間、帳戶（沒有就代理種類）、電腦、狀態；目前這一則', () => {
  const [row] = Q.historyList([{ id: 'a', title: 't', updatedAt: 1, provider: 'Claude', deviceName: '書房', deviceOnline: true, running: true }]);
  assert.equal(Q.historyDesc(row, '3 小時前', '工作帳戶'), '3 小時前 · 工作帳戶 · 書房 · 執行中');
  assert.equal(Q.historyDesc(row, '3 小時前', null), '3 小時前 · Claude · 書房 · 執行中');
  assert.equal(Q.historyDesc(row, '', null, true), '目前這一則 · Claude · 書房 · 執行中');
  const [off] = Q.historyList([{ id: 'b', title: 't', updatedAt: 1, deviceName: '書房', deviceOnline: false, unread: true }]);
  assert.equal(Q.historyDesc(off, '昨天', null), '昨天 · 書房（離線） · 有新的回覆');
  const [bare] = Q.historyList([{ id: 'c', title: 't', updatedAt: 1 }]);
  assert.equal(Q.historyDesc(bare, '', null), '');
  assert.equal(Q.historyDesc(null, 'x', 'y'), '');
  const [wait] = Q.historyList([{ id: 'd', title: 't', updatedAt: 1, waiting: true }]);
  assert.equal(Q.historyDesc(wait, '剛剛', 'A'), '剛剛 · A · 等你回應');
  const [bg] = Q.historyList([{ id: 'e', title: 't', updatedAt: 1, background: true }]);
  assert.equal(Q.historyDesc(bg, '', 'A'), 'A · 背景工作執行中');
});

test('刪掉一則、全部刪掉、空白畫面不列面板上這一則', () => {
  const rows = Q.historyList([{ id: 'a', updatedAt: 3 }, { id: 'b', updatedAt: 2 }, { id: 'c', updatedAt: 1 }]);
  assert.deepEqual(Q.historyWithout(rows, 'b').map((r) => r.id), ['a', 'c']);
  assert.deepEqual(Q.historyWithout(rows, 'zzz').map((r) => r.id), ['a', 'b', 'c']);
  assert.deepEqual(Q.historyWithout(rows, null, true), []);
  assert.deepEqual(Q.historyWithout(null, 'a'), []);
  assert.deepEqual(Q.historyForEmpty(rows, 'a').map((r) => r.id), ['b', 'c']);
  assert.deepEqual(Q.historyForEmpty(rows, null).map((r) => r.id), ['a', 'b', 'c']);
  assert.deepEqual(Q.historyForEmpty(undefined, 'a'), []);
});
