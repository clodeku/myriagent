// 滑鼠互動才有的兩個效果（第十二批，2026-12-03），共用一組 pointerover／pointermove（每個影格最多處理一次）：
// 一、空白頁的全像視差：滑鼠在空白的新對話、沒有分頁的窗格上移動時，背景的網格與雷達圈往反方向移一點、前景的準星往同方向多移一點（有深度）。
//     只把位置寫成那個容器的 --holo-x／--holo-y（-1～1；fx.css 以 @property 登記成不繼承，重算樣式的只有它和它的偽元素），
//     偽元素的 transform 以轉場跟上（合成器），離開就回到中間。
// 二、程式碼框的行準星：滑鼠在程式碼上時，那一行有一條淡淡的帳戶色橫帶、右邊寫第幾行。橫帶是程式碼框裡的一個元素（第一次滑過才建立），
//     只以 transform 上下移；按著滑鼠（在選取文字）時藏起來。
// 都只在有滑鼠（hover: hover、pointer: fine）、沒有要求減少動態、沒有關掉動態效果時才有；純裝飾，不連動任何數據，平常沒有任何成本。
import { h } from './util.js';
import { calmMotion } from './theme.js';
import { holoShift, codeLineAt } from './fxrules.js';

let inited = false;

export function initHoverFx() {
  if (inited) return;
  inited = true;
  if (!window.matchMedia || !window.matchMedia('(hover: hover) and (pointer: fine)').matches) return;
  let holo = null;      // 正在視差的容器（.draft 或有 .pane-empty 的 .pane-body）
  let code = null;      // 正在畫行準星的 .code
  let raf = 0, cx = 0, cy = 0, pressed = false;

  const holoOff = () => {
    if (!holo) return;
    holo.style.removeProperty('--holo-x');
    holo.style.removeProperty('--holo-y');
    holo = null;
  };
  const codeOff = () => {
    if (code && code._cline) code._cline.classList.remove('on');
    code = null;
  };
  const paint = () => {
    raf = 0;
    if (holo) {
      if (!holo.isConnected) holo = null;
      else {
        const s = holoShift(cx, cy, holo.getBoundingClientRect());
        if (holo._hx !== s.x) { holo._hx = s.x; holo.style.setProperty('--holo-x', String(s.x)); }
        if (holo._hy !== s.y) { holo._hy = s.y; holo.style.setProperty('--holo-y', String(s.y)); }
      }
    }
    if (code) {
      const pre = code._pre, line = code._cline;
      if (!pre || !pre.isConnected || !line || !line.isConnected) { code = null; return; }
      const m = code._metrics;
      const pr = pre.getBoundingClientRect();
      const i = pressed ? -1 : codeLineAt(cy, pr.top, m.pad, m.lh, m.lines);
      if (i < 0) { line.classList.remove('on'); return; }
      if (line._i !== i) {
        line._i = i;
        line.style.transform = 'translateY(' + Math.round(pr.top - code.getBoundingClientRect().top + m.pad + i * m.lh) + 'px)';
        line.dataset.n = String(i + 1);
      }
      line.classList.add('on');
    }
  };
  const schedule = () => { if (!raf) raf = requestAnimationFrame(paint); };

  document.addEventListener('pointerover', (e) => {
    if (e.pointerType !== 'mouse' || !(e.target instanceof Element)) return;
    const t = e.target;
    // 空白頁
    const empty = t.closest('.draft, .pane-empty');
    const area = empty ? (empty.classList.contains('pane-empty') ? empty.parentElement : empty) : null;
    if (area !== holo) {
      holoOff();
      if (area && !calmMotion()) { holo = area; holo._hx = holo._hy = null; }
    }
    // 程式碼框（圖表的原始碼收起來時沒有 pre 可指）
    const pre = t.closest('.code > pre');
    const block = pre ? pre.parentElement : null;
    if (block !== code) {
      codeOff();
      if (block && !calmMotion()) {
        const cs = getComputedStyle(pre);
        const lh = parseFloat(cs.lineHeight), pad = parseFloat(cs.paddingTop) || 0;
        const text = pre.textContent || '';
        const lines = text ? text.replace(/\n$/, '').split('\n').length : 0;
        if (lh > 0 && lines >= 2) {
          if (!block._cline || !block._cline.isConnected) {
            block._cline = h('span', { class: 'fx-cline', 'aria-hidden': 'true' });
            block.append(block._cline);
          }
          block._cline.style.height = lh + 'px';
          block._cline._i = -1;
          block._pre = pre;
          block._metrics = { lh, pad, lines };
          code = block;
        }
      }
    }
    if (holo || code) { cx = e.clientX; cy = e.clientY; schedule(); }
  }, { passive: true });
  document.addEventListener('pointermove', (e) => {
    if (!holo && !code) return;
    cx = e.clientX;
    cy = e.clientY;
    pressed = e.buttons !== 0;
    schedule();
  }, { passive: true });
  const leave = () => { holoOff(); codeOff(); };
  document.addEventListener('pointerleave', leave);
  window.addEventListener('blur', leave);
}
