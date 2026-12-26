// 設定頁「版本與更新 → 使用問題記錄」（只有桌面；宿主 AgentHub.Problems.cs，docs/problem-log.md）：
// 開關、這台電腦最近記下的問題、匯出成檔案、在瀏覽器打開填好的 GitHub 新議題、清除。記錄只存在這台，這裡沒有任何自動送出。
// 清單的內容是宿主遮蔽過的文字，一律以 textContent 放入
import { h, fmtRelative, fmtDateTime } from './util.js';
import { post, state } from './store.js';
import { switchControl, confirmDialog } from './ui.js';

/** 清單平常只列這麼多，其他的按「顯示全部」 */
const SHOWN = 5;

let current = null;   // 開著的設定頁裡的那一塊

export function problemSection(set, row) {
  const sw = switchControl({ checked: state.settings.problemLog !== false, label: '記錄使用問題', onChange: (v) => set('problemLog', v) });
  const list = h('ul', { class: 'prob-list' });
  const note = h('div', { class: 'set-desc prob-note', text: '讀取中…' });
  const more = h('button', { type: 'button', class: 'prob-more', hidden: true, onClick: () => { all = true; render(); } });
  const report = h('button', { type: 'button', class: 'btn sm', text: '回報問題…', title: '在瀏覽器打開 GitHub 的新議題，內容先填好版本與最近的問題；你看過、按下送出才會公開', hidden: true, onClick: () => post({ cmd: 'problemReport' }) });
  const exportBtn = h('button', { type: 'button', class: 'btn sm', text: '匯出', title: '存成文字檔，放在「下載」資料夾', onClick: () => post({ cmd: 'problemExport' }) });
  const clear = h('button', { type: 'button', class: 'btn sm', text: '清除', disabled: true, onClick: clearAll });
  let data = null;
  let all = false;

  async function clearAll() {
    const r = await confirmDialog({ title: '清除使用問題記錄？', message: '刪除這台電腦記下的全部問題。之後發生的照樣會記。', confirmLabel: '清除', danger: true });
    if (r.ok) post({ cmd: 'problemClear' });
  }

  function render() {
    const items = data ? data.items : [];
    list.replaceChildren(...(all ? items : items.slice(0, SHOWN)).map((p) => h('li', { class: 'prob', dataset: { kind: p.kind } },
      h('span', { class: 'prob-kind', text: p.label }),
      h('span', { class: 'prob-text', text: p.message, title: p.message }),
      h('span', { class: 'prob-when', text: (p.count > 1 ? p.count + ' 次・' : '') + fmtRelative(p.lastAt), title: fmtDateTime(p.lastAt) }))));
    list.hidden = items.length === 0;
    more.hidden = all || items.length <= SHOWN;
    more.textContent = `顯示全部 ${items.length} 個`;
    const rest = data ? data.total - items.length : 0;
    note.hidden = items.length > 0 && !(all && rest > 0);
    note.textContent = !data ? '讀取中…' : items.length === 0 ? '目前沒有記到問題。' : `另有 ${rest} 個較早的問題在匯出的檔案裡。`;
    clear.disabled = items.length === 0;
    report.hidden = !(data && data.canReport);
  }

  const node = h('div', null,
    row('記錄使用問題', 'app 當掉、出錯、操作失敗、代理的一輪失敗或畫面停住時，記下發生了什麼、幾次、哪個版本與之前的幾個操作，保留 90 天，讓之後的版本知道要改善哪裡。'
      + '記錄只存在這台電腦，不會自動傳出去；對話內容、檔案名稱、網址、帳戶與電腦名稱都不會寫進去。', sw, 'problemLog'),
    h('div', { class: 'set-row set-row-block' },
      h('div', { class: 'set-text' }, h('div', { class: 'set-label', text: '最近的問題' }), note),
      list, more,
      h('div', { class: 'set-actions prob-actions' }, clear, exportBtn, report)));
  current = {
    apply(m) {
      data = { items: Array.isArray(m.items) ? m.items : [], total: m.total || 0, canReport: !!m.canReport };
      if (!data.items.length) all = false;
      render();
    },
  };
  post({ cmd: 'problems' });
  return { node, refresh() { sw.input.checked = state.settings.problemLog !== false; }, dispose() { current = null; } };
}

/** 宿主的 problems（讀記錄檔的結果） */
export function applyProblems(m) {
  if (current) current.apply(m);
}
