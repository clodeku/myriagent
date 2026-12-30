// 臨時對話（右上角的對話鈕開的浮動面板，2026-11-11 使用者要求；quickchat.js）的純規則：面板的位置與大小、朗讀的分段。

/** 面板記號（workspace 的 dock、quickChat 的 paneId）：第一個面板與獨立視窗裡的那一個 */
export const QUICK_DOCK = 'quick:dock';

/**
 * 同一個畫面最多同時開幾個面板（2026-12-30 使用者要求：可以同時開多個臨時對話）。再多就開成獨立視窗，或先關掉一個——
 * 每個面板都是一個完整的對話畫面，也要留得下位置
 */
export const QUICK_MAX_PANELS = 6;

/** 第 n 個面板（從 1 起）的記號：第一個是 QUICK_DOCK，之後 quick:dock:2、quick:dock:3… */
export function dockToken(n) {
  return n > 1 ? QUICK_DOCK + ':' + n : QUICK_DOCK;
}

/** 按右上角的對話鈕要開哪一種（存 'window'＝獨立視窗；沒存＝畫面上的面板） */
export const QUICK_BUTTON_KEY = 'myriagent.quickChat.button.v1';

/** 〔瀏覽器版〕移到獨立視窗時輸入框裡還沒送出的字：{ id, text, at }，新的視窗讀了就刪掉 */
export const QUICK_HANDOFF_KEY = 'myriagent.quickChat.handoff.v1';

/** 移過去的字放多久還算數（視窗被瀏覽器擋下時不會有人來讀） */
export const QUICK_HANDOFF_MS = 60000;

/** 讀移過去的字：是這一則、還沒過期才用；其他回空字串 */
export function handoffText(stored, id, now) {
  let v = null;
  try { v = JSON.parse(stored || 'null'); } catch { v = null; }
  if (!v || typeof v !== 'object' || v.id !== id || typeof v.text !== 'string' || typeof v.at !== 'number') return '';
  return now - v.at >= 0 && now - v.at < QUICK_HANDOFF_MS ? v.text : '';
}

/** 面板的位置與大小存在 localStorage（每個瀏覽器、桌面各自） */
export const QUICK_RECT_KEY = 'myriagent.quickChat.rect.v1';

/** 上次用的帳戶 */
export const QUICK_ACCOUNT_KEY = 'myriagent.quickChat.account.v1';

/** 自動朗讀回覆（2026-11-17 使用者要求：預設開；每個瀏覽器、桌面各自記，只記關掉的 '0'） */
export const QUICK_AUTO_SPEAK_KEY = 'myriagent.quickChat.autoSpeak.v1';

/** 自動朗讀開著嗎：沒存過（null）就是開 */
export function autoSpeakEnabled(stored) {
  return stored !== '0';
}

/**
 * 一輪結束時自動朗讀哪一則：最後一則使用者訊息之後的最後一則代理回覆（有文字的）；中間的「我查一下」不念，只念最後的回答。
 * items 是依順序的項目（{ id, kind, text?, html? }）；沒有回覆回 null
 */
export function turnReplyId(items) {
  if (!Array.isArray(items)) return null;
  for (let i = items.length - 1; i >= 0; i--) {
    const it = items[i];
    if (!it) continue;
    if (it.kind === 'User') return null;
    if (it.kind === 'Assistant' && ((typeof it.html === 'string' && it.html.trim()) || (typeof it.text === 'string' && it.text.trim()))) return it.id || null;
  }
  return null;
}

export const QUICK_MIN_W = 320;
export const QUICK_MIN_H = 360;

/** 視窗比這個窄（手機）時面板鋪滿頂端列以下 */
export const QUICK_FULL_BELOW = 600;

/**
 * 面板的位置與大小：存下的照用、拉回視窗裡（視窗變小了也看得到標題列）；沒存過是靠右上角、寬 420、高為視窗的 70%。
 * 視窗窄於 QUICK_FULL_BELOW（手機）或比最小高度還矮時鋪滿頂端列以下
 */
export function panelRect(saved, vw, vh, top = 48) {
  const margin = 12;
  if (vw < QUICK_FULL_BELOW || vh < QUICK_MIN_H + top + margin) return { x: 0, y: top, w: vw, h: Math.max(200, vh - top), full: true };
  const maxW = vw - margin * 2;
  const maxH = vh - top - margin;
  const num = (v) => (typeof v === 'number' && Number.isFinite(v) ? v : null);
  let w = num(saved && saved.w) ?? Math.min(420, maxW);
  let h = num(saved && saved.h) ?? Math.round(Math.min(maxH, Math.max(QUICK_MIN_H, vh * 0.7)));
  w = Math.min(Math.max(w, QUICK_MIN_W), maxW);
  h = Math.min(Math.max(h, QUICK_MIN_H), maxH);
  let x = num(saved && saved.x) ?? vw - w - margin;
  let y = num(saved && saved.y) ?? top + 4;
  x = Math.min(Math.max(x, margin), vw - w - margin);
  y = Math.min(Math.max(y, top), vh - 40);
  return { x: Math.round(x), y: Math.round(y), w: Math.round(w), h: Math.round(h), full: false };
}

const overlaps = (a, b) => a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;

/** 面板之間的空隙、放不下時錯開的距離 */
const PANEL_GAP = 12;
const PANEL_CASCADE = 28;

/**
 * 再開一個面板放哪裡：open 是已經開著的面板的位置（最後一個在最前面）。存下的位置沒有蓋到別的面板就照用；蓋到了就排在開著的面板左邊、
 * 右邊（同一個高度）；都放不下才從最前面的那一個往左下錯開——標題列都露得出來，下緣（輸入框）不超出視窗
 */
export function nextPanelRect(saved, open, vw, vh, top = 48) {
  const r = panelRect(saved, vw, vh, top);
  const others = Array.isArray(open) ? open.filter((o) => o && !o.full) : [];
  if (r.full || !others.length || !others.some((o) => overlaps(r, o))) return r;
  for (let i = others.length - 1; i >= 0; i--) {
    const o = others[i];
    for (const x of [o.x - r.w - PANEL_GAP, o.x + o.w + PANEL_GAP]) {
      if (x < PANEL_GAP || x + r.w > vw - PANEL_GAP) continue;
      const c = panelRect({ x, y: o.y, w: r.w, h: r.h }, vw, vh, top);
      if (!others.some((b) => overlaps(c, b))) return c;
    }
  }
  const front = others[others.length - 1];
  let x = front.x, y = front.y;
  for (let i = 0; i <= others.length; i++) {
    x -= PANEL_CASCADE;
    y += PANEL_CASCADE;
    if (x < PANEL_GAP || y + QUICK_MIN_H + PANEL_GAP > vh) { x = vw - r.w - PANEL_GAP; y = top + 4 + i * PANEL_CASCADE; }
    if (!others.some((o) => Math.abs(o.x - x) < 20 && Math.abs(o.y - y) < 20)) break;
  }
  return panelRect({ x, y, w: r.w, h: Math.max(QUICK_MIN_H, Math.min(r.h, vh - PANEL_GAP - y)) }, vw, vh, top);
}

/**
 * 要把某一則臨時對話放進哪個面板（點了它的系統通知）：panels 是開著的面板（最後一個在最前面），一個 { id, draft, text }——
 * 面板上是哪一則、是不是還沒送出的草稿、輸入框有沒有字。回 { index, same }：
 * same＝它本來就開在那個面板；否則是最前面那個沒動過的新對話；都沒有就 { index: -1 }＝另開一個，已經開滿了（max）才換掉最前面的
 */
export function panelForConversation(panels, id, max = QUICK_MAX_PANELS) {
  const list = Array.isArray(panels) ? panels : [];
  const same = list.findIndex((p) => p && p.id === id);
  if (same >= 0) return { index: same, same: true };
  for (let i = list.length - 1; i >= 0; i--) {
    const p = list[i];
    if (p && p.draft && !(p.text || '').trim()) return { index: i, same: false };
  }
  return { index: list.length < max ? -1 : list.length - 1, same: false };
}

/**
 * 朗讀的分段（瀏覽器的語音合成一次念太長會在中途停下）：照句號、問號、驚嘆號、換行切，每段不超過 max 字，
 * 太長的一句照逗號、再照字數切；空白的段落丟掉
 */
export function speechChunks(text, max = 160) {
  if (typeof text !== 'string') return [];
  const out = [];
  const push = (s) => { const t = s.trim(); if (t) out.push(t); };
  const sentences = text.replace(/\r\n/g, '\n').split(/(?<=[。！？!?；;])|\n+/);
  let buf = '';
  for (const raw of sentences) {
    const s = (raw || '').trim();
    if (!s) continue;
    if (s.length > max) {
      push(buf); buf = '';
      let part = '';
      for (const piece of s.split(/(?<=[，,、：:])/)) {
        if ((part + piece).length > max) { push(part); part = ''; }
        if (piece.length > max) { for (let i = 0; i < piece.length; i += max) push(piece.slice(i, i + max)); continue; }
        part += piece;
      }
      push(part);
      continue;
    }
    if ((buf + s).length > max) { push(buf); buf = ''; }
    buf += (buf ? ' ' : '') + s;
  }
  push(buf);
  return out;
}

/** 朗讀的文字（瀏覽器版從畫面上的回覆取）：程式碼區塊換成一句說明、空白合併（同 C# 的 QuickChatRules.SpeechText） */
export const CODE_BLOCK_SPOKEN = '（這裡有一段程式碼，略過）';

// ───── 歷史（2026-12-20 使用者要求：保留最近 10 則，開面板時可以回顧與接續） ─────

/** 留最近幾則（同 C# 的 QuickChatRules.KeepRecent；宿主的 quickChatHistory 另帶 keep） */
export const QUICK_KEEP = 10;

/** 歷史清單裡標題最多顯示幾個字 */
export const QUICK_TITLE_MAX = 60;

const str = (v) => (typeof v === 'string' && v ? v : null);

/**
 * quickChatHistory 的 items → 歷史清單的列：新到舊（同時間的照原本的順序）、最多 keep 則、形狀不對與 id 重複的丟掉。
 * 一列 { id, title, updatedAt, accountId, provider, deviceId, deviceName, offline, status }（offline＝瀏覽器版：留著它的那台電腦現在離線）；
 * status 取最要緊的一個：'waiting'（等你回應）> 'running' > 'background' > 'unread'，都沒有是 null
 */
export function historyList(items, keep = QUICK_KEEP) {
  if (!Array.isArray(items)) return [];
  const seen = new Set();
  const rows = [];
  items.forEach((it, i) => {
    if (!it || typeof it !== 'object' || !str(it.id) || seen.has(it.id)) return;
    seen.add(it.id);
    rows.push({
      id: it.id,
      title: historyTitle(it.title),
      updatedAt: typeof it.updatedAt === 'number' && Number.isFinite(it.updatedAt) ? it.updatedAt : 0,
      accountId: str(it.accountId),
      provider: str(it.provider),
      deviceId: str(it.deviceId),
      deviceName: str(it.deviceName),
      offline: it.deviceOnline === false,
      status: it.waiting === true ? 'waiting' : it.running === true ? 'running' : it.background === true ? 'background' : it.unread === true ? 'unread' : null,
      i,
    });
  });
  rows.sort((a, b) => (b.updatedAt - a.updatedAt) || (a.i - b.i));
  const n = Number.isInteger(keep) && keep > 0 ? keep : QUICK_KEEP;
  return rows.slice(0, n).map(({ i, ...row }) => row);
}

/** 歷史清單的標題：第一則問的話（宿主取的標題）；空的是「（沒有標題）」、太長截短 */
export function historyTitle(title) {
  const t = typeof title === 'string' ? title.replace(/\s+/g, ' ').trim() : '';
  if (!t) return '（沒有標題）';
  return t.length > QUICK_TITLE_MAX ? t.slice(0, QUICK_TITLE_MAX - 1) + '…' : t;
}

const STATUS_TEXT = { waiting: '等你回應', running: '執行中', background: '背景工作執行中', unread: '有新的回覆' };

/**
 * 一列下面的說明：「3 小時前 · 帳戶 · 電腦 · 執行中」——time 是呼叫端格式化好的時間、account 是帳戶的名稱（沒有就用代理種類）；空的略過。
 * current＝面板上開著的就是這一則：最前面寫「目前這一則」；'other'＝開在同一個畫面的另一個面板（點了是切到那個面板）
 */
export function historyDesc(row, time, account, current = false) {
  if (!row) return '';
  const parts = [];
  if (current === 'other') parts.push('開在另一個面板');
  else if (current) parts.push('目前這一則');
  if (time) parts.push(time);
  const who = str(account) || row.provider;
  if (who) parts.push(who);
  if (row.deviceName) parts.push(row.offline ? row.deviceName + '（離線）' : row.deviceName);
  if (row.status && STATUS_TEXT[row.status]) parts.push(STATUS_TEXT[row.status]);
  return parts.join(' · ');
}

/** 從清單拿掉一則（刪掉之後先這樣畫，宿主或伺服器回的新清單到了再換）；all＝全部 */
export function historyWithout(rows, id, all = false) {
  if (!Array.isArray(rows) || all) return [];
  return rows.filter((r) => r && r.id !== id);
}

/** 空白畫面（新的臨時對話）列的最近幾則：不含面板上這一則（草稿不在清單裡，一般用不到） */
export function historyForEmpty(rows, currentId) {
  return Array.isArray(rows) ? rows.filter((r) => r && r.id !== currentId) : [];
}
