// 臨時對話（2026-11-11 使用者要求：右上角的對話鈕開一個浮動面板，問日常、不屬於任何專案的問題；可以選帳戶、模型與推理強度，
// 不用選工作資料夾；回覆可以按「朗讀」念出來）。帳戶在面板裡對話標頭的帳戶晶片換（同一般對話），模型與推理強度在輸入區。
// 面板裡嵌的是一般的對話畫面（workspace 的 dock）：宿主以 quickChat 開草稿（header.ephemeral），第一次送出才建立。
// 留最近 10 則（2026-12-20 使用者要求：保留最近 10 則，開面板時可以回顧與接續；以前關掉面板就刪掉）：關掉面板送 quickChatEnd
// （宿主留著已建立的、只留最近幾則，還沒送出的草稿直接丟掉；瀏覽器版送 close，那台電腦自己只留最近幾則）；
// 歷史清單（quickChatHistory）在標題列的「歷史」鈕與新的臨時對話的空白畫面，點一則就開回面板接著問，每一則可以刪掉。
// 同時開好幾個、獨立於主視窗之外（2026-12-30 使用者要求）：一個面板是一個 QuickPanel，各有自己的 dock 記號（quickchatrules.dockToken），
// 標題列的「再開一個」在旁邊多開一個；「移到獨立視窗」與對話鈕的右鍵選單開獨立視窗——桌面是宿主的小視窗（quickChatWindow，縮小、關掉
// 主視窗都不影響它，可以釘在最上層），瀏覽器版是瀏覽器的彈出視窗。獨立視窗載入同一份網頁（?mode=popout&quick=1，state.quickWindow），
// 裡面只有一個填滿整個視窗的 QuickPanel（openQuickWindow）。手機維持一次一個、不開獨立視窗。
// 朗讀：桌面交給宿主以語音通知同一個 SAPI 念（speakItem）；瀏覽器版從畫面上的回覆取文字、以瀏覽器的語音念（voice.js 的 readAloud）。
// 自動朗讀一個念完才念下一個，不打斷別的臨時對話正在念的。純規則在 quickchatrules.js
import { h, setHidden, fmtRelative } from './util.js';
import { icon } from './icons.js';
import { post, state, isHub, isCollaborator, accountOf, emit } from './store.js';
import { isDraftId } from './liverules.js';
import { toast, openMenu, closeMenu, confirmDialog } from './ui.js';
import { readAloud, stopReadAloud, primeSpeech, setSpeakFilter } from './voice.js';
import { isHandheld } from './voicemsgrules.js';
import * as ws from './workspace.js';
import {
  dockToken, QUICK_MAX_PANELS, QUICK_BUTTON_KEY, QUICK_HANDOFF_KEY, handoffText, nextPanelRect, panelForConversation,
  QUICK_RECT_KEY, QUICK_ACCOUNT_KEY, QUICK_AUTO_SPEAK_KEY, QUICK_MIN_W, QUICK_MIN_H, QUICK_KEEP, panelRect, speechChunks, CODE_BLOCK_SPOKEN, autoSpeakEnabled,
  historyList, historyDesc, historyWithout, historyForEmpty,
} from './quickchatrules.js';

const panels = [];   // 建立過的面板（關掉的藏著、下次再用）；獨立視窗裡只有一個
const stack = [];    // 開著的面板的前後順序：最後一個在最前面
let history = [];    // 留著的臨時對話（historyList 的列，新到舊）
let keep = QUICK_KEEP;
const MENU_WAIT_MS = 4000;
/** 面板的 z-index 從這裡起（chat.css 的 .qc）：最多 QUICK_MAX_PANELS 個，在對話框（900）與選單（1000）下面 */
const Z_BASE = 60;

const read = (key) => { try { return localStorage.getItem(key); } catch { return null; } };
const write = (key, v) => { try { if (v == null) localStorage.removeItem(key); else localStorage.setItem(key, v); } catch { /* 存不了就算了 */ } };

const coarseMq = typeof window.matchMedia === 'function' ? window.matchMedia('(pointer: coarse)') : null;
/** 手機、平板的瀏覽器版：不開獨立視窗（只會變成另一個分頁，或跳出主畫面的網頁 app） */
const canOpenWindow = () => !isHub || !isHandheld({ coarsePointer: !!(coarseMq && coarseMq.matches), userAgent: navigator.userAgent, maxTouchPoints: navigator.maxTouchPoints });
/** 畫面窄到面板鋪滿（手機）：一次一個 */
const singleOnly = () => panelRect(null, window.innerWidth, window.innerHeight, topOf()).full;
const buttonOpensWindow = () => canOpenWindow() && read(QUICK_BUTTON_KEY) === 'window';
/** 最前面的面板（沒有開著的是 null） */
const front = () => stack[stack.length - 1] || null;

/** 頂端列的對話鈕（app.js 插在設定鈕之前）：按一下開或關面板，右鍵有「再開一個」「獨立視窗」 */
export function quickChatButton() {
  const btn = h('button', { type: 'button', id: 'btnQuickChat', class: 'ibtn qc-toggle', 'aria-label': '臨時對話', 'aria-pressed': 'false' }, icon('chat'));
  btn.addEventListener('click', () => {
    if (buttonOpensWindow()) { openWindow(); return; }
    // 開著好幾個時不知道要關哪一個：給選單（再開一個、全部關掉）
    if (stack.length > 1) { showButtonMenu(btn); return; }
    toggleQuickChat();
  });
  btn.addEventListener('contextmenu', (e) => { e.preventDefault(); e.stopPropagation(); showButtonMenu(btn); });
  paintButton(btn);
  return btn;
}

function paintButton(btn = document.getElementById('btnQuickChat')) {
  if (!btn) return;
  const on = stack.length > 0;
  btn.classList.toggle('on', on);
  btn.setAttribute('aria-pressed', String(on));
  btn.title = (buttonOpensWindow() ? '臨時對話：開一個獨立視窗' : '臨時對話') + '（不屬於任何專案；留最近 10 則，可以回顧、接著問）'
    + (singleOnly() || (coarseMq && coarseMq.matches) ? '' : '\n按右鍵：再開一個' + (canOpenWindow() ? '、開成獨立視窗' : ''));
}

function showButtonMenu(anchor) {
  const items = [];
  const more = !singleOnly();
  items.push({
    label: stack.length ? '再開一個臨時對話' : '新的臨時對話', icon: 'plus', disabled: stack.length > 0 && (!more || stack.length >= QUICK_MAX_PANELS),
    title: stack.length >= QUICK_MAX_PANELS ? '這個畫面已經開了 ' + QUICK_MAX_PANELS + ' 個，先關掉一個或開成獨立視窗' : null, onSelect: () => openAnother(),
  });
  if (canOpenWindow()) items.push({ label: '新的臨時對話（獨立視窗）', icon: 'popout', title: '獨立於主視窗之外：主視窗縮小、關掉都不影響它', onSelect: () => openWindow() });
  if (stack.length) items.push({ type: 'sep' }, { label: stack.length > 1 ? '全部關掉（留在歷史裡）' : '關掉（留在歷史裡）', icon: 'x', onSelect: () => { for (const p of [...stack]) p.close(); } });
  if (canOpenWindow()) {
    const on = buttonOpensWindow();
    items.push({ type: 'sep' }, { label: '按這顆鈕就開獨立視窗', checked: on, onSelect: () => { write(QUICK_BUTTON_KEY, on ? null : 'window'); paintButton(); } });
  }
  openMenu(anchor, items, { placement: 'bottom-end', minWidth: 240, className: 'qc-menu', force: true });
}

/** init 與帳戶清單變了（app.js）：協作人與彈出視窗不顯示對話鈕；面板上的帳戶名稱跟著更新 */
export function refreshQuickChat() {
  const btn = document.getElementById('btnQuickChat');
  const hide = isCollaborator() || state.mode === 'popout';
  if (btn) { setHidden(btn, hide); paintButton(btn); }
  if (hide && !state.quickWindow) for (const p of [...stack]) p.close();
  for (const p of panels) {
    p.paintAccount();
    // 開面板時還沒有可用的帳戶、現在有了：接著開
    if (p.open && !p.pending && !p.currentId) p.request(read(QUICK_ACCOUNT_KEY));
  }
}

export function toggleQuickChat(force) {
  const want = typeof force === 'boolean' ? force : !stack.length;
  if (want) { if (stack.length) front().focus(); else panelToOpen().show(); } else for (const p of [...stack]) p.close();
}

/** 拿一個關著的面板來開（第一個優先：位置是使用者自己擺的）；都開著就多建一個 */
function panelToOpen() {
  const free = panels.find((p) => !p.open);
  if (free) return free;
  const p = new QuickPanel(dockToken(panels.length + 1), false);
  panels.push(p);
  return p;
}

/** 再開一個面板（標題列的「再開一個」、對話鈕的選單）。wantId＝開歷史裡的那一則 */
function openAnother(wantId) {
  if (stack.length && singleOnly()) return false;
  if (stack.length >= QUICK_MAX_PANELS) {
    toast('這個畫面最多同時開 ' + QUICK_MAX_PANELS + ' 個臨時對話' + (canOpenWindow() ? '，可以把其中幾個移到獨立視窗' : '，先關掉一個再開'));
    return false;
  }
  panelToOpen().show(wantId);
  return true;
}

/** 開一個獨立視窗（新的臨時對話）：桌面由宿主開小視窗，瀏覽器版由傳輸層開瀏覽器的彈出視窗；新的視窗自己開草稿 */
function openWindow() {
  post({ cmd: 'quickChatWindow', conversationId: null });
}

/** 臨時對話的獨立視窗（app.js 收到第一則 init、?quick=1）：整個視窗就是一個臨時對話。o＝{ conversationId（要接著用的那一則）, topMost } */
export function openQuickWindow(o = {}) {
  let p = panels[0];
  if (!p) { p = new QuickPanel(dockToken(1), true); panels.push(p); }
  p.setPinned(o.topMost === true);
  // 〔瀏覽器版〕從面板移過來的：輸入框裡還沒送出的字
  if (isHub && o.conversationId) { p.carry = handoffText(read(QUICK_HANDOFF_KEY), o.conversationId, Date.now()); write(QUICK_HANDOFF_KEY, null); }
  p.show(o.conversationId || null);
}

/** 獨立視窗裡目前的對話（app.js 的視窗標題）；沒有是 null */
export function quickWindowConv() {
  return state.quickWindow && panels[0] ? ws.dockedConv(panels[0].token) : null;
}

/** 獨立視窗的快速鍵（app.js）：再開一個獨立視窗 */
export function openQuickSibling() { if (canOpenWindow()) openWindow(); }

function usableAccounts() {
  return (state.accounts || []).filter((a) => a && a.status === 'ready');
}

// ───── 一個面板 ─────

class QuickPanel {
  /** win＝獨立視窗裡的那一個：填滿整個視窗，沒有拖曳、關閉鈕（視窗自己有），多一個「釘在最上層」 */
  constructor(token, win) {
    this.token = token;
    this.win = win;
    this.open = false;
    this.pending = false;  // 送了 quickChat（或要開回歷史裡的一則）、還沒嵌進來
    this.menuWanted = 0;   // 按了「歷史」鈕、在等清單回來的時間（回來就開選單）
    this.emptyBox = null;  // 新的臨時對話空白畫面裡的最近清單（ConvView 重畫空白畫面時換掉）
    this.carry = '';       // 要放進下一個嵌進來的對話的字：伺服器重開過草稿不見了、瀏覽器版移到獨立視窗帶過來的
    this.rect = null;      // 使用者擺的位置與大小（視窗變小時畫面上的會被拉回來，這裡留著原本的）
    this.placed = null;    // 上一次由程式設的大小：ResizeObserver 看到的和它不同才是使用者拉的
    this.build();
  }

  build() {
    const btn = (field, ic, label, onClick, cls = '') => {
      const b = h('button', { type: 'button', class: 'ibtn sm' + (cls ? ' ' + cls : ''), title: label, 'aria-label': label, dataset: { field } }, icon(ic));
      b.addEventListener('click', () => onClick(b));
      return b;
    };
    // 自動朗讀回覆（2026-11-17 使用者要求，預設開）：每一輪回答完自動念最後的回答；每個面板、視窗共用同一個開關
    this.btnAuto = btn('quickAutoSpeak', 'speaker', '自動朗讀回覆', () => {
      const on = !autoSpeakOn();
      write(QUICK_AUTO_SPEAK_KEY, on ? null : '0');
      for (const p of panels) p.paintAuto();
      if (on) primeSpeech(); else stopSpeaking();
    }, 'qc-auto');
    // 歷史（2026-12-20）：留著的最近幾則，點一則開回面板接著問
    this.btnHist = btn('quickHistory', 'clock', '歷史：回顧、接續最近的臨時對話', (b) => this.toggleHistoryMenu(b));
    this.btnHist.setAttribute('aria-haspopup', 'menu');
    this.btnHist.setAttribute('aria-expanded', 'false');
    const btnNew = btn('quickRestart', 'plus', '新的臨時對話（目前這一則留在歷史裡）', () => this.restart(this.accountId()));
    this.btnMore = btn('quickAnother', 'windowPlus', this.win ? '再開一個獨立視窗' : '再開一個，同時問別的（目前這一則照常開著）', () => { if (this.win) openWindow(); else openAnother(); });
    this.btnOut = this.win ? null : btn('quickPopout', 'popout', '移到獨立視窗（主視窗縮小、關掉都不影響它）', () => this.moveToWindow());
    // 釘在最上層：只有桌面的獨立視窗做得到
    this.btnPin = this.win && !isHub ? btn('quickPin', 'pin', '釘在最上層', () => { this.setPinned(!this.pinned); post({ cmd: 'quickChatPin', on: this.pinned }); }, 'qc-pin') : null;
    const btnStop = btn('quickStopSpeak', 'stop', '停止朗讀', () => stopSpeaking());
    const btnClose = this.win ? null : btn('quickClose', 'x', '關掉（這一則留在歷史裡，下次可以接著問）', () => this.close());
    const head = h('div', { class: 'qc-head' }, icon('chat', 'qc-ic'), h('span', { class: 'qc-title', text: '臨時對話' }), h('span', { class: 'grow' }),
      this.btnAuto, this.btnHist, btnNew, this.btnMore, this.btnOut, this.btnPin, btnStop, btnClose);
    const body = h('div', { class: 'qc-body' });
    this.empty = h('div', { class: 'qc-empty', hidden: true, dataset: { field: 'quickEmpty' } });
    const el = this.el = h('div', { class: 'qc' + (this.win ? ' win' : ''), hidden: true, role: this.win ? null : 'dialog', 'aria-label': '臨時對話', dataset: { field: 'quickChat' } }, head, body, this.empty);
    // 獨立視窗：放在 .app 的直欄裡（瀏覽器版的連線狀態列在它上面），高度由那一欄決定；浮動面板蓋在畫面上
    (this.win ? document.getElementById('app') || document.body : document.body).append(el);
    // 瀏覽器版的自動朗讀：在面板裡點按或按鍵（送出問題的那一下）時先解開發聲的限制（iPhone 要在點按當下念過一句，voice.primeSpeech）
    const prime = () => { if (isHub && autoSpeakOn()) primeSpeech(); };
    el.addEventListener('pointerdown', () => { this.raise(); prime(); }, { capture: true, passive: true });
    el.addEventListener('focusin', () => this.raise());
    el.addEventListener('keydown', prime, { capture: true });
    ws.registerDock(this.token, body, (id, reason, released) => this.onDock(id, reason, released));
    this.paintAuto();
    if (this.win) return;
    this.dragHead(head);
    const ro = new ResizeObserver(() => {
      if (!this.open || el.classList.contains('full')) return;
      const b = el.getBoundingClientRect();
      if (!this.placed || Math.abs(b.width - this.placed.w) >= 1 || Math.abs(b.height - this.placed.h) >= 1) this.saveRect();
    });
    ro.observe(el);
    window.addEventListener('resize', () => { if (this.open) this.place(); });
  }

  /** 面板上現在是哪一個（嵌著的、或正在等它載入的） */
  get currentId() {
    const cv = ws.dockedConv(this.token);
    return cv ? cv.id : ws.dockExpecting(this.token);
  }

  accountId() {
    const cv = ws.dockedConv(this.token);
    return (cv && cv.header && cv.header.accountId) || read(QUICK_ACCOUNT_KEY);
  }

  onDock(id, reason, released) {
    if (reason === 'mounted') {
      this.pending = false;
      const cv = this.carry ? ws.dockedConv(this.token) : null;
      if (cv) cv.restoreText(this.carry);
      this.carry = '';
      // 嵌進來的是新的草稿：空白畫面要列最近的幾則，清單重新要一次（剛放開的那一則這時才進歷史）
      requestHistory();
    }
    if (reason === 'failed') {
      // 要開回的那一則已經不在了（別處刪掉、超過保留數）：說明、開一個新的
      this.pending = false;
      this.carry = released && released.text ? released.text : this.carry;
      toast('那一則臨時對話已經不在了，開了一個新的');
      if (this.open) this.request(this.accountId());
    }
    if (reason === 'released' && this.open && !this.pending) {
      // 宿主關掉或刪除了（例如在歷史清單刪掉面板上這一則、在別的視窗結束；瀏覽器版伺服器重開過，還沒送出的草稿就不在了）：
      // 面板開著就開一個新的
      this.carry = released && isDraftId(released.id) ? released.text : '';
      ws.dockAutoFocus(this.token, !!(released && released.focused));
      this.request(this.accountId());
    }
    this.paintAccount();
    emit('quick-changed');
  }

  /** 沒有可用的帳戶就說明（歷史裡的那一則照樣開得回來看，上面有對話時不說） */
  paintAccount() {
    const none = !usableAccounts().length && !this.currentId;
    setHidden(this.empty, !none);
    if (none) this.empty.textContent = '沒有可用的帳戶：請先在儀表板登入一個帳戶。';
  }

  paintAuto() {
    const on = autoSpeakOn();
    this.btnAuto.setAttribute('aria-pressed', on ? 'true' : 'false');
    const label = on ? '自動朗讀回覆：開（按一下關掉）' : '自動朗讀回覆：關（按一下打開）';
    this.btnAuto.title = label;
    this.btnAuto.setAttribute('aria-label', label);
  }

  setPinned(on) {
    this.pinned = !!on;
    if (!this.btnPin) return;
    this.btnPin.setAttribute('aria-pressed', String(this.pinned));
    this.btnPin.title = this.pinned ? '已釘在最上層（按一下取消）' : '釘在最上層：切到別的視窗也看得到';
  }

  /** wantId＝要開回面板的那一則（歷史、點了它的系統通知）；沒給就接著面板上原本的，沒有就開新的 */
  show(wantId) {
    const opening = !this.open;
    this.open = true;
    setHidden(this.el, false);
    if (opening && !this.win) {
      // 已經開著別的：排在旁邊，不蓋住（quickchatrules.nextPanelRect）
      const open = stack.map((p) => p.shownRect());
      const saved = this === panels[0] ? readRect() : open.length ? { w: front().shownRect().w, h: front().shownRect().h } : readRect();
      this.rect = open.length ? nextPanelRect(saved, open, window.innerWidth, window.innerHeight, topOf()) : saved;
    }
    this.raise();
    this.place();
    paintButton();
    ws.setDock(this.token, true, true);
    const cv = ws.dockedConv(this.token);
    if (wantId && wantId !== this.currentId) this.openConversation(wantId);
    else if (cv) requestAnimationFrame(() => cv.focusInput());
    else if (!ws.dockExpecting(this.token)) this.request(read(QUICK_ACCOUNT_KEY));
    this.paintAccount();
  }

  /** 帶到最前面、游標放進輸入框 */
  focus() {
    this.raise();
    const cv = ws.dockedConv(this.token);
    if (cv) requestAnimationFrame(() => cv.focusInput());
  }

  raise() {
    if (!this.open || this.win || stack[stack.length - 1] === this) return;
    const i = stack.indexOf(this);
    if (i >= 0) stack.splice(i, 1);
    stack.push(this);
    stack.forEach((p, n) => { p.el.style.zIndex = String(Z_BASE + n); });
  }

  close() {
    if (!this.open) return;
    this.open = false;
    this.pending = false;
    this.carry = '';
    this.menuWanted = 0;
    if (this.btnHist.classList.contains('is-open')) closeMenu();
    this.release();
    ws.setDock(this.token, false, false);
    setHidden(this.el, true);
    const i = stack.indexOf(this);
    if (i >= 0) stack.splice(i, 1);
    paintButton();
  }

  /**
   * 面板放開上面的這一個（關掉面板、開新的、換成歷史裡的另一則）：桌面送 quickChatEnd（宿主把還沒送出的草稿丟掉，已經建立的留著、
   * 只留最近幾則）；瀏覽器版一律送 close（伺服器丟掉還沒送出的草稿；已經建立的只是這條連線不再看它，留在那台電腦、那台自己只留最近幾則）。
   * 2026-12-20 以前是刪掉（已建立的送 delete）。moved＝瀏覽器版把草稿移到獨立視窗：草稿在伺服器上由新的視窗接著用，不送 close。
   * 這一則正在念就停下（別的臨時對話照念）
   */
  release(moved = false) {
    const cv = ws.dockedConv(this.token);
    const id = cv ? cv.id : ws.dockExpecting(this.token);
    if (!id) return;
    stopSpeaking(id);
    // 下次照這次用的帳戶開（在對話標頭的帳戶晶片換過也算）
    if (cv && cv.header && cv.header.accountId) write(QUICK_ACCOUNT_KEY, cv.header.accountId);
    this.pending = true; // 放開時的 released 不要自己開新的
    ws.releaseDock(this.token, false);
    this.pending = false;
    if (!moved) post(isHub ? { cmd: 'close', conversationId: id } : { cmd: 'quickChatEnd', conversationId: id });
  }

  restart(accountId) {
    if (!usableAccounts().length) { this.paintAccount(); return; }
    this.release();
    this.request(accountId);
  }

  request(accountId) {
    if (!this.open || this.pending || !usableAccounts().length) { this.paintAccount(); return; }
    this.pending = true;
    if (accountId) write(QUICK_ACCOUNT_KEY, accountId);
    post({ cmd: 'quickChat', paneId: this.token, accountId: accountId || null });
  }

  /**
   * 移到獨立視窗：同一則對話換到新的視窗接著用（還沒送出的字也帶過去），這個面板關掉。
   * 桌面：宿主先讓新的視窗看著它，之後的 quickChatEnd 才不會把草稿丟掉；瀏覽器版：新的視窗自己 open 同一個 id，字經 localStorage 交過去
   */
  moveToWindow() {
    const cv = ws.dockedConv(this.token);
    const id = this.currentId;
    if (!id) { openWindow(); this.close(); return; }
    const text = cv ? cv.composer.ta.value : '';
    if (!isHub) {
      post({ cmd: 'quickChatWindow', conversationId: id, text });
      this.close();
      return;
    }
    // 上傳的附件記在這個分頁裡，新的視窗接不到
    if (cv && cv.composer.uploads.length) { toast('輸入框裡還有附件，先送出或拿掉附件再移到獨立視窗'); return; }
    if (text.trim()) write(QUICK_HANDOFF_KEY, JSON.stringify({ id, text, at: Date.now() }));
    post({ cmd: 'quickChatWindow', conversationId: id });
    this.release(isDraftId(id));
    this.close();
  }

  // ───── 歷史：留著的最近幾則（回顧、接著問、刪掉） ─────

  /** 「歷史」鈕：先向宿主要最新的清單，回來才開選單（再按一次是關掉） */
  toggleHistoryMenu(anchor) {
    if (anchor.classList.contains('is-open')) { closeMenu(); return; }
    this.menuWanted = Date.now();
    requestHistory();
  }

  /** 這一則開在哪裡：這個面板上（true）、同一個畫面的另一個面板（'other'）、都不是（false） */
  placeOf(id) {
    return id === this.currentId ? true : stack.some((p) => p !== this && p.currentId === id) ? 'other' : false;
  }

  rowDesc(row, place) {
    const acc = accountOf(row.accountId);
    return historyDesc(row, row.updatedAt ? fmtRelative(row.updatedAt) : '', acc ? acc.label : null, place);
  }

  showHistoryMenu() {
    const items = [{ type: 'header', label: history.length ? '最近的臨時對話（只留最近 ' + keep + ' 則）' : '還沒有留著的臨時對話（送出過的會留最近 ' + keep + ' 則）' }];
    for (const row of history) {
      const place = this.placeOf(row.id);
      items.push({
        label: row.title, desc: this.rowDesc(row, place), checked: place === true, cls: 'qc-hist-item',
        title: place === true ? '面板上開著的就是這一則' : place ? '切到開著它的面板' : '開回面板：回顧、接著問',
        onSelect: () => this.openConversation(row.id),
        side: { icon: 'trash', title: '刪掉這一則（連同紀錄）', onSelect: () => removeHistory(row) },
      });
    }
    items.push({ type: 'sep' });
    items.push({ label: '新的臨時對話', icon: 'plus', onSelect: () => this.restart(this.accountId()) });
    if (history.length) items.push({ label: '全部刪除…', icon: 'trash', danger: true, onSelect: () => removeAllHistory() });
    openMenu(this.btnHist, items, { placement: 'bottom-end', minWidth: 300, className: 'qc-hist', force: true });
  }

  /**
   * 把留著的那一則開回面板（回顧、接著問）：面板上原本的照 release 放開（草稿丟掉、已建立的留著）。
   * 已經開在另一個面板就切到那一個（同一個畫面裡一個對話只有一份畫面）
   */
  openConversation(id) {
    if (!this.open || !id || id === this.currentId) return;
    const other = stack.find((p) => p !== this && p.currentId === id);
    if (other) { other.focus(); return; }
    this.release();
    this.pending = true;
    ws.expectDock(this.token, id);
    // 桌面：宿主回的 conversation 帶面板的記號（那一則不在了就回一個新的草稿）；瀏覽器版：一般的 open，回覆照等著的 id 嵌進來
    post(isHub ? { cmd: 'open', conversationId: id } : { cmd: 'quickChat', paneId: this.token, conversationId: id, accountId: null });
  }

  paintEmptyHistory() {
    const box = this.emptyBox;
    if (!box) return;
    const rows = historyForEmpty(history, this.currentId);
    box.textContent = '';
    setHidden(box, !rows.length);
    if (!rows.length) return;
    box.append(h('div', { class: 'qc-recent-head', text: '最近的臨時對話（點一則接著問）' }));
    for (const row of rows) {
      const place = this.placeOf(row.id);
      const btn = h('button', { type: 'button', class: 'qc-recent-row' + (row.status ? ' has-status' : ''), title: place ? '切到開著它的面板' : '開回面板：回顧、接著問', dataset: { field: 'quickRecentRow', id: row.id } },
        h('span', { class: 'qc-recent-title', text: row.title }),
        h('span', { class: 'qc-recent-desc', text: this.rowDesc(row, place) }));
      btn.addEventListener('click', () => this.openConversation(row.id));
      box.append(btn);
    }
  }

  // ───── 位置與大小 ─────

  /** 畫面上的位置（給 nextPanelRect 避開） */
  shownRect() {
    const b = this.el.getBoundingClientRect();
    return { x: b.left, y: b.top, w: b.width, h: b.height, full: this.el.classList.contains('full') };
  }

  place() {
    if (this.win) return;
    const r = panelRect(this.rect, window.innerWidth, window.innerHeight, topOf());
    this.el.classList.toggle('full', r.full);
    setHidden(this.btnMore, r.full);
    setHidden(this.btnOut, r.full || !canOpenWindow());
    this.moveTo(r);
    this.el.style.width = r.w + 'px';
    this.el.style.height = r.h + 'px';
    this.placed = { w: r.w, h: r.h };
  }

  moveTo(r) {
    this.el.style.left = r.x + 'px';
    this.el.style.top = r.y + 'px';
  }

  /** 使用者拖過、拉過大小：記下來；第一個面板的存起來，下次開在同一個地方（其他的每次排在旁邊） */
  saveRect() {
    const b = this.el.getBoundingClientRect();
    if (b.width < QUICK_MIN_W / 2 || b.height < QUICK_MIN_H / 2) return;
    this.rect = { x: Math.round(b.left), y: Math.round(b.top), w: Math.round(b.width), h: Math.round(b.height) };
    this.placed = { w: this.rect.w, h: this.rect.h };
    if (this === panels[0]) write(QUICK_RECT_KEY, JSON.stringify(this.rect));
  }

  dragHead(head) {
    const el = this.el;
    head.addEventListener('pointerdown', (e) => {
      if (e.button !== 0 || el.classList.contains('full') || e.target.closest('button')) return;
      const b = el.getBoundingClientRect();
      const dx = e.clientX - b.left, dy = e.clientY - b.top;
      head.setPointerCapture(e.pointerId);
      const move = (ev) => this.moveTo(panelRect({ x: ev.clientX - dx, y: ev.clientY - dy, w: b.width, h: b.height }, window.innerWidth, window.innerHeight, topOf()));
      const up = () => {
        head.removeEventListener('pointermove', move);
        head.removeEventListener('pointerup', up);
        head.removeEventListener('pointercancel', up);
        this.saveRect();
      };
      head.addEventListener('pointermove', move);
      head.addEventListener('pointerup', up);
      head.addEventListener('pointercancel', up);
    });
  }
}

function topOf() {
  const bar = document.querySelector('.topbar');
  return bar ? Math.round(bar.getBoundingClientRect().bottom) : 48;
}

function readRect() {
  try { return JSON.parse(read(QUICK_RECT_KEY) || 'null'); } catch { return null; }
}

/**
 * 〔遠端〕重新連線之後（app.js；嵌著的、等著開回來的由 workspace.reopenAll 重送 open）：面板開著卻什麼都沒有＝斷線時要的草稿沒回來，
 * 重新要一個（以前面板就一直空著，要關掉再開）
 */
export function quickChatReconnected() {
  for (const p of panels) {
    if (!p.open || p.currentId) continue;
    p.pending = false;
    p.request(read(QUICK_ACCOUNT_KEY));
  }
}

// ───── 歷史清單（每個面板共用） ─────

function requestHistory() {
  post({ cmd: 'quickChatHistory' });
}

/** 宿主（瀏覽器版是伺服器）回的 quickChatHistory：{ keep, items }（app.js） */
export function onQuickChatHistory(m) {
  keep = Number.isInteger(m && m.keep) && m.keep > 0 ? m.keep : QUICK_KEEP;
  setHistory(historyList(m && m.items, keep));
  for (const p of panels) {
    const wanted = p.menuWanted && Date.now() - p.menuWanted < MENU_WAIT_MS && p.open;
    p.menuWanted = 0;
    if (wanted) p.showHistoryMenu();
  }
}

function setHistory(rows) {
  history = rows;
  for (const p of panels) p.paintEmptyHistory();
}

/** 刪掉歷史裡的一則：桌面由宿主直接刪（回新的清單），瀏覽器版照一般的刪除交給那台電腦（臨時對話不進回收區） */
function removeHistory(row) {
  post(isHub ? { cmd: 'delete', conversationId: row.id } : { cmd: 'quickChatDelete', conversationId: row.id });
  setHistory(historyWithout(history, row.id));
}

async function removeAllHistory() {
  const n = history.length;
  if (!n) return;
  const r = await confirmDialog({ title: '刪除全部的臨時對話？', message: '留著的 ' + n + ' 則臨時對話會連同紀錄一起刪掉，不能復原。', confirmLabel: '全部刪除', danger: true });
  if (!r.ok) return;
  if (isHub) for (const row of history) post({ cmd: 'delete', conversationId: row.id });
  else post({ cmd: 'quickChatDelete', all: true });
  setHistory(historyWithout(history, null, true));
}

/**
 * 新的臨時對話的空白畫面裡的「最近的臨時對話」（ConvView.renderEmpty 呼叫，每次重畫都拿新的元素）：開面板時就看得到、點一則接著問。
 * 沒有留著的就是空的（不佔位置）。conversationId 是那個畫面的對話（找它在哪個面板）
 */
export function quickHistoryBlock(conversationId) {
  const box = h('div', { class: 'qc-recent', hidden: true, dataset: { field: 'quickRecent' } });
  const p = panels.find((x) => x.currentId === conversationId);
  if (p) { p.emptyBox = box; p.paintEmptyHistory(); }
  return box;
}

/**
 * 系統通知點過來的是臨時對話（app.js 的 focusConversation）：開在某個面板上就把那個面板叫出來；quick＝宿主說它是留著的臨時對話
 * （面板關著時做完的那一則）——開回一個面板（quickchatrules.panelForConversation：沒動過的新對話、或另開一個）。都不開成分頁。回 true＝已處理
 */
export function focusQuickChat(id, quick) {
  if (!id || state.mode === 'popout' || isCollaborator()) return false;
  // 瀏覽器版的通知沒有帶是不是臨時對話：這一頁的歷史清單裡有它就是
  const plan = panelForConversation(stack.map((p) => {
    const cv = ws.dockedConv(p.token);
    return { id: p.currentId, draft: !!(cv && cv.header && cv.header.isDraft), text: cv ? cv.composer.ta.value : '' };
  }), id, singleOnly() ? 1 : QUICK_MAX_PANELS);
  if (plan.same) { stack[plan.index].focus(); return true; }
  if (!quick && !history.some((row) => row.id === id)) return false;
  if (plan.index < 0) openAnother(id);
  else { const p = stack[plan.index]; p.raise(); p.openConversation(id); }
  return true;
}

// ───── 朗讀 ─────

export function autoSpeakOn() {
  return autoSpeakEnabled(read(QUICK_AUTO_SPEAK_KEY));
}

// 在別的視窗（獨立視窗、主視窗）切了自動朗讀，或改了對話鈕要開哪一種：這裡的鈕跟著換
window.addEventListener('storage', (e) => {
  if (e.key === QUICK_AUTO_SPEAK_KEY) for (const p of panels) p.paintAuto();
  if (e.key === QUICK_BUTTON_KEY) paintButton();
});

/** 有哪個開著的面板嵌著這個對話嗎 */
function isQuick(conversationId) {
  return panels.some((p) => { const cv = p.open ? ws.dockedConv(p.token) : null; return !!cv && cv.id === conversationId; });
}

// 臨時對話不念語音通知的「完成」「失敗」：回覆自己會念（或使用者自己按朗讀），兩個聲音會疊在一起（桌面由宿主自己不念）
setSpeakFilter(isQuick);

let reading = null;      // 瀏覽器版正在念的 { id（對話）, btn（那則回覆的朗讀鈕，念完換回來） }
const waiting = [];      // 等著自動朗讀的（別的臨時對話正在念）：{ id, btn, chunks }，一個對話只留最新的一則

/**
 * 回覆的「朗讀」鈕（items.js 經 ConvView 的 ctx 呼叫）：桌面交給宿主念，瀏覽器版自己念畫面上的文字（念的時候再按一次是停止）。
 * auto＝一輪結束時的自動朗讀：念不出來不跳提示；別的臨時對話正在念就排在它後面，同一個對話的換成新的這一則
 */
export function speakItem(conversationId, itemId, mdEl, btn, auto = false) {
  if (!isHub) {
    post(auto ? { cmd: 'speakItem', conversationId, itemId, auto: true } : { cmd: 'speakItem', conversationId, itemId });
    return;
  }
  if (btn && reading && btn === reading.btn && !auto) { stopSpeaking(); return; }
  const text = textOf(mdEl);
  if (!text) { if (!auto) toast('這則沒有可以朗讀的文字'); return; }
  const job = { id: conversationId, btn: btn || null, chunks: speechChunks(text) };
  if (auto && reading && reading.id !== conversationId) {
    dropWaiting(conversationId);
    waiting.push(job);
    return;
  }
  if (!auto) waiting.length = 0;
  if (!startReading(job) && !auto) toast('這個瀏覽器不能朗讀', 'error');
}

function dropWaiting(conversationId) {
  for (let i = waiting.length - 1; i >= 0; i--) if (waiting[i].id === conversationId) waiting.splice(i, 1);
}

function startReading(job) {
  setReading(job);
  const started = readAloud(job.chunks, () => { if (reading === job) nextReading(); });
  if (!started && reading === job) setReading(null);
  return started;
}

function nextReading() {
  setReading(null);
  const next = waiting.shift();
  if (next) startReading(next);
}

function setReading(job) {
  if (reading && reading.btn) reading.btn.classList.remove('speaking');
  reading = job;
  if (job && job.btn) job.btn.classList.add('speaking');
}

/** 臨時對話的一輪正常結束了（ConvView.scheduleTurnEnd）：自動朗讀開著就念這一輪最後的回答 */
export function quickTurnEnded(conversationId, itemId, mdEl, btn) {
  if (!autoSpeakOn() || !isQuick(conversationId)) return;
  speakItem(conversationId, itemId, mdEl, btn, true);
}

/** 停止朗讀；給了對話只停它的（面板關掉、換成別的：別的臨時對話照念） */
function stopSpeaking(conversationId = null) {
  if (!isHub) { post(conversationId ? { cmd: 'speakStop', conversationId } : { cmd: 'speakStop' }); return; }
  if (conversationId) {
    dropWaiting(conversationId);
    if (!reading || reading.id !== conversationId) return;
  } else waiting.length = 0;
  setReading(null);
  stopReadAloud();
  nextReading();
}

/** 畫面上的回覆 → 念的文字：程式碼區塊換成一句說明（同 C# 的 QuickChatRules.SpeechText） */
function textOf(mdEl) {
  if (!mdEl) return '';
  const copy = mdEl.cloneNode(true);
  for (const pre of copy.querySelectorAll('pre, .code-wrap')) pre.replaceWith(document.createTextNode('\n' + CODE_BLOCK_SPOKEN + '\n'));
  for (const junk of copy.querySelectorAll('button, svg, .code-copy')) junk.remove();
  for (const block of copy.querySelectorAll('p, li, h1, h2, h3, h4, h5, h6, tr, blockquote')) block.append(document.createTextNode('\n'));
  return (copy.textContent || '').replace(/[ \t]+/g, ' ').replace(/\n\s*\n+/g, '\n').trim();
}
