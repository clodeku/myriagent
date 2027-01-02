// 燈箱的圖片下載：載入時顯示下載進度與檔案大小（以前只有一個轉圈，不知道多大、還要多久）。
// <img> 自己載看不到收了多少，所以經伺服器轉送的圖片（/m/、/f/）改由網頁抓下來、邊收邊回報，收完以 blob: 網址交給燈箱的圖片：
// - 瀏覽器版：一個請求串流到底（總長是 Content-Length），中途斷線從斷掉的位置接著要（Range），不從頭來。
// - 桌面看其他電腦的圖片：宿主一次最多給 8 MB、而且收完才交給網頁，看不到途中的進度，所以一段一段要（viewerrules.segmentEnd），
//   每段到了就是進度；以前不帶 Range 一次要，超過 8 MB 的圖只有前面那一截。
// - 手機換網路時連線常常不會報錯、只是再也沒有資料：太久沒收到就當成斷線，照樣接著要。
// 伺服器拒絕（檔案不在、不給看）或重試完還是不行就算失敗，燈箱改回把網址直接交給 <img>（伺服器對它另有退路：「圖片已不存在」的佔位圖）。
// 這台電腦的檔案（/media）馬上就有，不經這裡。數字的規則在 viewerrules.js。
import { isHub } from './store.js';
import { fetchMediaPart } from './hubapi.js';
import { LOAD_RETRY_MS, stallMs, segmentEnd, parseContentRange } from './viewerrules.js';

/** 這個網址要不要自己抓、顯示進度：本站的 /m/（媒體），瀏覽器版另有 /f/（檔案） */
export function showsProgress(url) {
  try {
    const u = new URL(url, location.href);
    return u.origin === location.origin && (u.pathname.startsWith('/m/') || (isHub && u.pathname.startsWith('/f/')));
  } catch {
    return false;
  }
}

/** 伺服器明確拒絕、或接不起來（重試也一樣，不接著要） */
class Refused extends Error {}

/** 一張圖的下載：state 是 loading（phase：wait 還沒收到、down 收著、retry 斷線等著接）、done（src 是 blob: 網址）、failed */
class ImageLoad {
  constructor(url, onChange) {
    this.url = url;
    this.onChange = onChange;
    this.state = 'loading';
    this.phase = 'wait';
    this.loaded = this.total = 0;
    this.src = null;
    this.dropped = false;
    this.req = null; // 在途的請求（AbortController）
    this.chunks = [];
    this.type = '';
    this.etag = null;
    this.seg = null; // 桌面：上一段的大小與花的時間
    this.run();
  }

  async run() {
    let fails = 0;
    while (this.state === 'loading') {
      const before = this.loaded;
      try {
        if (await this.request()) { this.finish(); return; }
        fails = 0;
      } catch (e) {
        if (this.dropped) return;
        if (this.loaded > before) fails = 0;
        if (e instanceof Refused || fails >= LOAD_RETRY_MS.length) { this.fail(); return; }
        this.phase = 'retry';
        this.onChange(this);
        await new Promise((r) => setTimeout(r, LOAD_RETRY_MS[fails++]));
      }
    }
  }

  /** 要一次（從已經收到的位置起），收完回 true；還有下一段回 false；斷線丟錯 */
  async request() {
    const from = this.loaded;
    const range = !isHub ? 'bytes=' + from + '-' + segmentEnd(from, this.total, this.seg) : from > 0 ? 'bytes=' + from + '-' : null;
    const t0 = performance.now();
    const ctl = this.req = new AbortController();
    let timer = setTimeout(() => ctl.abort(), stallMs(false));
    const alive = () => { clearTimeout(timer); timer = setTimeout(() => ctl.abort(), stallMs(true)); };
    try {
      return await this.receive(from, range, ctl.signal, alive, t0);
    } finally {
      clearTimeout(timer);
    }
  }

  async receive(from, range, signal, alive, t0) {
    const res = await fetchMediaPart(this.url, signal, range);
    if (!res.ok) {
      // 5xx 是暫時的（來源電腦忙碌、剛好重新連線）：等一下再要
      if (res.status >= 500) throw new Error(String(res.status));
      throw new Refused(String(res.status));
    }
    alive();
    const etag = res.headers.get('ETag');
    if (res.status === 206) {
      const r = parseContentRange(res.headers.get('Content-Range'));
      // 起點不對、途中檔案變了：接不起來
      if (!r || r.start !== from || (from > 0 && (r.total !== this.total || (etag && this.etag && etag !== this.etag)))) throw new Refused('range');
      this.total = r.total;
    } else {
      // 整份（接著要的也可能回整份：來源電腦離線時伺服器改給縮圖）：從頭算
      this.chunks = [];
      this.loaded = 0;
      this.total = Number(res.headers.get('Content-Length')) || 0;
    }
    this.etag = etag;
    this.type = res.headers.get('Content-Type') || '';
    this.phase = 'down';
    this.onChange(this);
    if (res.body && typeof res.body.getReader === 'function') {
      const reader = res.body.getReader();
      for (;;) {
        const { done, value } = await reader.read();
        if (done) break;
        alive();
        this.add(value);
      }
    } else {
      this.add(new Uint8Array(await res.arrayBuffer()));
    }
    this.seg = { bytes: this.loaded - from, ms: performance.now() - t0 };
    if (this.total > 0 && this.loaded < this.total) {
      if (res.status === 206 && this.loaded > from) return false;
      throw new Error('本文提早結束');
    }
    return true;
  }

  add(bytes) {
    this.chunks.push(bytes);
    this.loaded += bytes.byteLength;
    this.onChange(this);
  }

  finish() {
    if (this.dropped) return;
    this.src = URL.createObjectURL(new Blob(this.chunks, this.type ? { type: this.type } : undefined));
    this.chunks = [];
    this.total = this.loaded;
    this.state = 'done';
    this.onChange(this);
  }

  fail() {
    this.chunks = [];
    this.state = 'failed';
    this.onChange(this);
  }

  /** 不要了：停下、放掉（伺服器與來源電腦的名額馬上空出來） */
  drop() {
    this.onChange = () => {};
    this.dropped = true;
    if (this.req) this.req.abort();
    this.chunks = [];
    if (this.src) URL.revokeObjectURL(this.src);
    this.src = null;
    if (this.state === 'loading') this.state = 'failed';
  }
}

/** 燈箱目前的下載：看著的那張與前後張 */
export class ImageLoads {
  constructor(onChange) {
    this.onChange = onChange;
    this.map = new Map();
  }

  get(url) { return this.map.get(url) || null; }

  /** 開始下載（已經在下載、下載完的用原來那份；失敗過的重新來） */
  start(url) {
    const old = this.map.get(url);
    if (old && old.state !== 'failed') return old;
    const l = new ImageLoad(url, this.onChange);
    this.map.set(url, l);
    return l;
  }

  drop(url) {
    const l = this.map.get(url);
    if (!l) return;
    this.map.delete(url);
    l.drop();
  }

  /** 換到 url：還在下載的別張停下（網路都給看著的這張），下載完的只留 near 裡的 */
  focus(url, near) {
    for (const [u, l] of Array.from(this.map)) {
      if (u !== url && !(l.state === 'done' && near.includes(u))) this.drop(u);
    }
  }

  /** 燈箱關了：還在下載的停下 */
  stop() { for (const [u, l] of Array.from(this.map)) if (l.state !== 'done') this.drop(u); }

  clear() { for (const u of Array.from(this.map.keys())) this.drop(u); }
}
