// 〔遠端〕瀏覽器版開新對話（伺服器草稿）的等待：從按下到 conversation 回來之間記著，沒送出去、掉在斷掉的連線裡、被拒都不會無聲無息
// （規則與由來在 liverules.js 的「開新對話的等待」）。桌面的草稿由宿主直接開，不走這裡。
// 補送只在新的 init（重連之後；上一條連線的回覆不會再來）與使用者按「再試一次」時：同一條連線是照順序、不會掉的，多送只會多開一份。
import { h } from './util.js';
import { icon } from './icons.js';
import { post, state, on } from './store.js';
import { spinner, toast } from './ui.js';
import { check as checkConnection } from './transport.js';
import { track, forget } from './cmdtrack.js';
import { newWaitStep, newWaitView, newWaitRejected, newWaitIndex, newWaitShown, NEW_WAIT_SHOW_MS, NEW_WAIT_KEEP_MS } from './liverules.js';

const TICK_MS = 500;
/** 伺服器換版重新載入時留給新頁面的那一筆（sessionStorage） */
const KEEP_KEY = 'myriagent.app.newConversation.v1';

/**
 * 依送出順序：{ accountId, paneId, deviceId, swap, cover, away, at, sentAt, checkedAt, failed, rejected, commandId, unwanted, el }。
 * swap＝草稿換位（workspace.js：換電腦、伺服器重開後重建；{ paneId, index, text, oldId?, carry? }）；cover＝在窗格上蓋一塊說明；
 * away＝使用者先去看別的分頁了，說明先收著；unwanted＝取消了或補送過的：回來就關掉
 */
let waits = [];
/** workspace.js 給的：bodyOf(paneId)＝窗格放對話的那一塊（窗格不在了是 null）、fallback()＝窗格不在時改用哪個窗格的 id */
let host = null;
let timer = 0;

export function initNewWaits(o) {
  host = o;
  on('hub-live', paint);
}

function isLive() {
  return !!(state.connection && state.connection.state === 'online' && state.hubInit);
}

/** 開一份新草稿：送 newConversation 並記著，直到 takeDraft 收到它 */
export function requestDraft({ accountId = null, paneId, deviceId = null, swap = null, cover = true }) {
  // 重建的草稿（swap）帶著打到一半的字：不和「＋」或別的草稿互相取代，每一份都要開回來（2027-01-01 以前撞到就丟掉，字跟著不見）
  if (cover && !swap) {
    // 同一個窗格還在等一樣的（等不到又按一次）：不多開一份。失敗的那一筆再按就是再試一次
    const same = waits.find((w) => w.cover && !w.swap && !w.unwanted && w.paneId === paneId);
    if (same && same.accountId === accountId && same.deviceId === deviceId) { if (same.failed) retry(same); return; }
    if (same) cancel(same);
  }
  const w = { accountId, paneId, deviceId, swap, cover, away: false, at: Date.now(), sentAt: 0, checkedAt: 0, failed: null, rejected: false, commandId: null, unwanted: false, el: null };
  waits.push(w);
  send(w);
  if (!timer) timer = setInterval(tick, TICK_MS);
  setTimeout(paint, NEW_WAIT_SHOW_MS + 10);
  paint();
}

function send(w) {
  const msg = { cmd: 'newConversation', accountId: w.accountId, paneId: w.paneId };
  if (w.deviceId) msg.deviceId = w.deviceId;
  if (w.commandId) forget(w.commandId);
  w.checkedAt = 0;
  w.failed = null;
  w.rejected = false;
  const id = post(msg);
  w.commandId = typeof id === 'string' && id ? id : null;
  w.sentAt = w.commandId ? Date.now() : 0; // 沒連著：等新的 init
  if (w.commandId) track(w.commandId, { onSettle: (result, code) => settled(w, id, result, code) });
}

/** Cmd 的結果：只有被拒的要處理（接受的等 conversation 回來；unknown 是新的 init，由 resendNewWaits 補送） */
function settled(w, id, result, code) {
  if (result !== 'rejected' || w.commandId !== id || !waits.includes(w)) return;
  // 限流之後還沒重送連線就斷了：伺服器沒處理，連回來再送
  if (code === 'not_sent') { w.sentAt = 0; paint(); return; }
  w.rejected = true;
  fail(w, newWaitRejected(code));
  paint();
}

/** 開不起來：窗格上有說明的留著（可以再試一次）；換電腦的草稿原本的還在、沒有蓋住，提示一次就好 */
function fail(w, text) {
  w.failed = text;
  w.away = false;
  if (w.cover) return;
  toast('沒有換成功：' + text, 'error');
  drop(w);
}

/**
 * 收到新草稿（conversation 帶 paneId、isDraft）。回 null＝不是在等的（照一般的放法）；{ unwanted: true }＝不要的，已經請伺服器關掉；
 * { swap }＝在等的那一份
 */
export function takeDraft(msg) {
  const hd = msg.header || {};
  const i = newWaitIndex(waits, { paneId: msg.paneId, deviceId: hd.deviceId || null, accountId: hd.accountId || null });
  if (i < 0) return null;
  const w = waits[i];
  drop(w);
  if (!w.unwanted) return { swap: w.swap };
  post({ cmd: 'close', conversationId: msg.conversationId });
  return { unwanted: true };
}

/** 新的 init：上一條連線送的不會再回來了，還要的全部再送一次；被伺服器拒絕的留著讓使用者決定 */
export function resendNewWaits() {
  for (const w of waits.filter((x) => x.unwanted)) drop(w);
  for (const w of waits.slice()) {
    if (w.rejected) continue;
    if (!host.bodyOf(w.paneId)) w.paneId = host.fallback();
    send(w);
  }
  paint();
}

/**
 * 等的時候在同一個窗格切到別的對話（分頁、側欄）：不蓋住它，也不要過一會兒又跳出一個新對話——當成取消。
 * 伺服器重開後重建的草稿帶著打到一半的字，照樣重建，只把說明收起來
 */
export function leaveNewWait(paneId) {
  for (const w of waits.filter((x) => x.cover && !x.unwanted && x.paneId === paneId)) {
    if (w.swap) w.away = true;
    else cancel(w);
  }
  paint();
}

/** 這個窗格上現在蓋著說明（自動切過來的分頁不要拿走焦點：字會打進蓋住的對話） */
export function newWaitCovers(paneId) {
  return waits.some((w) => w.el && w.paneId === paneId);
}

/** 草稿又換了一次電腦：之前那次的不要了 */
export function dropSwapsOf(oldId) {
  for (const w of waits.filter((x) => x.swap && x.swap.oldId === oldId && !x.unwanted)) cancel(w);
}

function retry(w) {
  if (w.sentAt && !w.rejected) ghost(w); // 之前那一份可能只是很慢：晚到的關掉，不多開一個分頁
  w.at = Date.now();
  send(w);
  paint();
}

function cancel(w) {
  if (w.sentAt && !w.rejected) ghost(w);
  drop(w);
}

function ghost(w) {
  waits.push(Object.assign({}, w, { unwanted: true, swap: null, el: null, cover: false }));
}

function drop(w) {
  waits = waits.filter((x) => x !== w);
  if (w.commandId && !waits.some((x) => x.commandId === w.commandId)) forget(w.commandId);
  if (w.el) { w.el.remove(); w.el = null; }
  if (!waits.some((x) => !x.unwanted) && timer) { clearInterval(timer); timer = 0; }
}

function tick() {
  const live = isLive();
  const now = Date.now();
  for (const w of waits.slice()) {
    if (w.unwanted) continue;
    const step = newWaitStep(w, { live, now });
    if (step === 'send') send(w);
    else if (step === 'check') { w.checkedAt = now; checkConnection(); }
    else if (step === 'fail') fail(w, '伺服器一直沒有回應，請再試一次。');
  }
  paint();
}

// ───── 窗格上的說明 ─────

function paint() {
  const live = isLive();
  const now = Date.now();
  const top = newWaitShown(waits);
  for (const w of waits) {
    if (!w.cover) continue;
    const v = top.has(w) ? newWaitView(w, { live, now }) : null;
    const body = v && host.bodyOf(w.paneId);
    if (!body) { if (w.el) { w.el.remove(); w.el = null; } continue; }
    if (!w.el) w.el = build(w);
    if (w.el.parentNode !== body) {
      // 底下還是原本的對話：焦點留在它的輸入框會把字打進別的對話
      if (body.contains(document.activeElement)) document.activeElement.blur();
      body.append(w.el);
    }
    const e = w.el._els;
    if (e.title.textContent !== v.title) e.title.textContent = v.title;
    if (e.text.textContent !== v.text) e.text.textContent = v.text;
    if (e.text.hidden !== !v.text) e.text.hidden = !v.text;
    if (e.spin.hidden !== !v.busy) e.spin.hidden = !v.busy;
    if (e.warn.hidden !== v.busy) e.warn.hidden = v.busy;
    if (e.retry.hidden !== !v.retry) e.retry.hidden = !v.retry;
    if (w.el.dataset.failed !== String(v.retry)) w.el.dataset.failed = String(v.retry);
  }
}

function build(w) {
  const spin = spinner();
  const warn = icon('error', 'new-wait-ic');
  const title = h('div', { class: 'new-wait-title' });
  const text = h('div', { class: 'new-wait-text', hidden: true });
  const again = h('button', { type: 'button', class: 'btn acc', dataset: { field: 'newWaitRetry' }, text: '再試一次', hidden: true, onClick: () => retry(w) });
  // 伺服器重開後重建的草稿帶著打到一半的字：取消的話字就沒了，不給
  const stop = h('button', { type: 'button', class: 'btn', dataset: { field: 'newWaitCancel' }, text: '取消', hidden: !!(w.swap && w.swap.text), onClick: () => cancel(w) });
  const el = h('div', { class: 'new-wait', role: 'status' }, h('div', { class: 'new-wait-box' },
    h('div', { class: 'new-wait-mark', 'aria-hidden': 'true' }, spin, warn), title, text, h('div', { class: 'new-wait-btns' }, again, stop)));
  el._els = { spin, warn, title, text, retry: again };
  return el;
}

// ───── 伺服器換版的重新載入 ─────

/** 重新載入之前（liveview.js 的 saveDrafts）：還在等的留給新的頁面接著開 */
export function keepNewWait() {
  const w = waits.find((x) => x.cover && !x.unwanted && !x.rejected);
  try {
    if (w) window.sessionStorage.setItem(KEEP_KEY, JSON.stringify({ accountId: w.accountId, deviceId: w.deviceId, paneId: w.paneId, at: Date.now() }));
    else window.sessionStorage.removeItem(KEEP_KEY);
  } catch { /* 存不下：重新載入之後要再按一次 */ }
}

/** 第一則 init、版面還原之後：接著開重新載入之前還在等的那一個 */
export function takeKeptNewWait() {
  let o = null;
  try {
    const raw = window.sessionStorage.getItem(KEEP_KEY);
    if (raw !== null) window.sessionStorage.removeItem(KEEP_KEY);
    o = raw ? JSON.parse(raw) : null;
  } catch {
    return null;
  }
  if (!o || typeof o !== 'object' || !(Date.now() - o.at < NEW_WAIT_KEEP_MS)) return null;
  const str = (v) => (typeof v === 'string' && v ? v : null);
  return { accountId: str(o.accountId), deviceId: str(o.deviceId), paneId: str(o.paneId) };
}
