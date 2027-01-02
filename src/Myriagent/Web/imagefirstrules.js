// 經伺服器轉送的圖片先放縮圖、看得到的才載原圖（純規則；DOM 的部分在 imagefirst.js）。
// 起因：手機打開圖很多的對話（一輪十幾張、每張好幾 MB），對話欄一次向伺服器要幾十張原圖——觸控裝置還會把
//   較早的 40 則的圖先載進快取——每台來源電腦同時只能轉送 20 張、手機的下載又慢，排在後面的等滿 10 秒就被伺服器回 503。
//   整頁破圖；縮圖其實伺服器上都有，卻要等原圖重試三次都失敗才顯示。
// 做法：一開始就放縮圖（不經來源電腦），原圖只載看得到的、整頁同時最多 MAX_ORIGINALS 張，後來才看到的先載（使用者現在看的那一段），
//   捲走了的把名額讓出來。
// 2027-01-02 起換上去的不是原圖，是長邊最多 1280 的螢幕尺寸版（mediaretryrules.viewUrl；合計約是原圖的五分之一）；下面的「原圖」都是指它。
// 沒有 import（imagefirstrules.test.mjs 直接匯入）。

/** 整頁同時載幾張原圖 */
export const MAX_ORIGINALS = 4;

/** 縮圖這麼久還沒有結果就不等它，直接載原圖 */
export const THUMB_WAIT_MS = 2500;

/** 原圖載過之後多久之內當成還在瀏覽器的快取裡（伺服器給的 max-age 是 5 分鐘）：重畫項目時直接用原圖，不會又從模糊變清楚 */
export const RECENT_MS = 4 * 60 * 1000;
const RECENT_MAX = 400;

/** 最近載過的原圖 */
export class RecentOriginals {
  constructor() { this.at = new Map(); }

  add(url, now) {
    this.at.delete(url);
    this.at.set(url, now);
    if (this.at.size > RECENT_MAX) this.at.delete(this.at.keys().next().value);
  }

  has(url, now) {
    const t = this.at.get(url);
    return t !== undefined && now - t < RECENT_MS;
  }
}

/**
 * 原圖的排隊：enter（看得到了）、leave（捲走了）、finish（載好或失敗）之後叫 step()，照它說的開始與取消。
 * 後進來的先載；名額滿了、有人在等時，正在載而已經捲走的取消（之後再看到它會重新 enter）
 */
export class OriginalQueue {
  constructor(max = MAX_ORIGINALS) {
    this.max = max;
    this.waiting = [];
    this.active = new Map(); // 正在載的 → 還看不看得到
    this.held = false;
  }

  /**
   * 先停著（燈箱開著：對話欄被整個蓋住，網路要讓給正在看的那張）：回傳正在載的，呼叫端取消它們；看得到的排回去，release 之後 step() 再開始
   */
  hold() {
    this.held = true;
    const cancel = [];
    for (const [key, near] of this.active) {
      cancel.push(key);
      if (near) this.waiting.push(key);
    }
    this.active.clear();
    return cancel;
  }

  release() { this.held = false; }

  has(key) { return this.active.has(key) || this.waiting.includes(key); }

  enter(key) {
    if (this.active.has(key)) { this.active.set(key, true); return; }
    if (!this.waiting.includes(key)) this.waiting.push(key);
  }

  leave(key) {
    if (this.active.has(key)) { this.active.set(key, false); return; }
    const i = this.waiting.indexOf(key);
    if (i >= 0) this.waiting.splice(i, 1);
  }

  finish(key) {
    this.active.delete(key);
    const i = this.waiting.indexOf(key);
    if (i >= 0) this.waiting.splice(i, 1);
  }

  /** 現在該開始載的與該取消的（呼叫端照做；開始的算進 active） */
  step() {
    const start = [];
    const cancel = [];
    while (!this.held && this.waiting.length) {
      if (this.active.size >= this.max) {
        const gone = Array.from(this.active).find(([, near]) => !near);
        if (!gone) break;
        this.active.delete(gone[0]);
        cancel.push(gone[0]);
      }
      const key = this.waiting.pop();
      this.active.set(key, true);
      start.push(key);
    }
    return { start, cancel };
  }
}
