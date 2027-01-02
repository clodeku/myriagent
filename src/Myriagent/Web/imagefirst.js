// 經伺服器轉送的圖片（瀏覽器版的對話、桌面看其他電腦的對話：/m/{鍵}）：先放縮圖，看得到的才換成清楚的，整頁同時只載幾張
// （DOM 的部分；規則與由來在 imagefirstrules.js）。
// 縮圖（/t/{鍵}?s=320）多半已經在伺服器上，馬上有東西看；清楚的是螢幕尺寸版（/t/{鍵}?s=1280，mediaretryrules.viewUrl；以前是原圖），
// 在旁邊載好才換上去，載不到就繼續顯示縮圖、照 mediaretryrules 的次數重試。
// 點開（燈箱）、下載、複製用的還是原圖的網址（data-lb-url），不經這裡；燈箱下載原圖的時候先顯示已經載過的螢幕尺寸版（loadedView）。
import { awaitSignal, askWhy } from './mediaretry.js';
import * as MR from './mediaretryrules.js';
import { OriginalQueue, RecentOriginals, THUMB_WAIT_MS } from './imagefirstrules.js';

const recs = new WeakMap();
const queue = new OriginalQueue();
const recent = new RecentOriginals();
let observer = null;
let report = () => {};

/** 回報用的函式（errorreport.js 安裝時給；mediaretry 的 report 同一個） */
export function setImageReporter(fn) {
  report = fn;
}

const absolute = (url) => {
  try { return new URL(url, location.href).href; } catch { return ''; }
};

/** 燈箱開著時對話欄的圖先停著（蓋住了看不到，網路讓給正在看的那張），關掉再接著載 */
export function holdOriginals(on) {
  if (on) {
    for (const rec of queue.hold()) stopProbe(rec);
  } else {
    queue.release();
    pump();
  }
}

/** 這張原圖的螢幕尺寸版剛在頁面上載過（在瀏覽器的快取裡，直接用就有）：回它的網址，沒有回 null */
export function loadedView(url) {
  const view = MR.viewUrl(absolute(url));
  return view && recent.has(view, Date.now()) ? view : null;
}

/** 先把螢幕尺寸版載進快取（燈箱的前後張），載好之後 loadedView 就有；不是經伺服器轉送的、已經有的不做，回 false */
export function preloadView(url, done) {
  const view = MR.viewUrl(absolute(url));
  if (!view || recent.has(view, Date.now())) return false;
  const img = new Image();
  img.onload = () => { recent.add(view, Date.now()); done(); };
  img.onerror = () => done();
  img.src = view;
  return true;
}

/** 這個網址先載哪一個：經伺服器轉送的是縮圖（清楚的剛載過就是它），其他的照原本的（預先載入較早的圖用，conversation.js） */
export function firstUrl(url) {
  const abs = absolute(url);
  return loadedView(url) || MR.thumbFallbackUrl(abs) || url;
}

/** 設定圖片的網址：先放縮圖、看得到才換成清楚的（剛載過、在瀏覽器的快取裡就直接用）；不是經伺服器轉送的直接用原本的 */
export function setImage(img, url) {
  const abs = absolute(url);
  const thumb = MR.thumbFallbackUrl(abs);
  const view = MR.viewUrl(abs);
  if (!thumb || recent.has(view, Date.now()) || typeof IntersectionObserver !== 'function') {
    img.src = view || url;
    return img;
  }
  const rec = { img, url: view, thumb, phase: 'thumb', settled: false, hasThumb: false, thumbFailed: false, near: false, retry: MR.newRetryState(), probe: null, timer: 0, thumbTimer: 0, unwait: null };
  recs.set(img, rec);
  img.addEventListener('load', () => {
    if (rec.hasThumb || rec.phase !== 'thumb') return;
    rec.settled = rec.hasThumb = true;
    // 縮圖的長寬四捨五入過：之後換上清楚的時框的比例照縮圖的，下面的內容不會動一兩個像素
    if (img.naturalWidth && img.naturalHeight) img.style.aspectRatio = img.naturalWidth + ' / ' + img.naturalHeight;
    want(rec);
  });
  img.src = thumb;
  // 對話欄自己捲動：提前量要給 scrollMargin（rootMargin 只算視窗的邊）；不認得它的瀏覽器就是看得到才載
  if (!observer) observer = new IntersectionObserver(onSeen, { rootMargin: '200px 0px', scrollMargin: '200px 0px' });
  observer.observe(img);
  return img;
}

function onSeen(entries) {
  for (const e of entries) {
    const rec = recs.get(e.target);
    if (!rec || rec.phase !== 'thumb') continue;
    rec.near = e.isIntersecting;
    if (rec.near) {
      if (!rec.settled && !rec.thumbTimer) rec.thumbTimer = setTimeout(() => { rec.settled = true; want(rec); }, THUMB_WAIT_MS);
      want(rec);
    } else {
      queue.leave(rec);
    }
  }
  pump();
}

/** 看得到、縮圖有結果了、不在等重試：排隊載清楚的。接著重試都失敗過的有次數與間隔的上限（MR.onSignal） */
function want(rec) {
  if (rec.phase !== 'thumb' || !rec.near || !rec.settled || rec.timer || queue.has(rec)) return;
  if (rec.retry.failed && !MR.onSignal(rec.retry, Date.now())) return;
  queue.enter(rec);
  pump();
}

function pump() {
  const { start, cancel } = queue.step();
  for (const rec of cancel) stopProbe(rec);
  for (const rec of start) load(rec);
}

function stopProbe(rec) {
  const probe = rec.probe;
  rec.probe = null;
  if (!probe) return;
  probe.onload = probe.onerror = null;
  probe.removeAttribute('src'); // 中止下載：伺服器與來源電腦的名額馬上空出來
}

function load(rec) {
  const probe = new Image();
  rec.probe = probe;
  // 不先 decode()：伺服器給的可能還是原圖（上千萬像素），手機上四張一起解碼可能超過 iPhone 的上限；換上去時照顯示的大小解碼
  probe.onload = () => { if (rec.probe === probe) swap(rec, probe); };
  probe.onerror = () => { if (rec.probe === probe) failed(rec); };
  probe.src = rec.url;
}

/** 清楚的載好了：換上去（和畫面同一格解碼，不會閃一下空白） */
function swap(rec, probe) {
  const { img } = rec;
  recent.add(rec.url, Date.now());
  MR.onMediaLoaded(rec.retry);
  release(rec);
  rec.phase = 'done';
  img.decoding = 'sync';
  img.addEventListener('load', () => { rec.probe = null; }, { once: true });
  rec.probe = probe; // 換上去之前留著：瀏覽器用同一份，不會再下載一次
  img.src = rec.url;
}

function release(rec) {
  queue.finish(rec);
  rec.probe = null;
  clearTimeout(rec.timer);
  clearTimeout(rec.thumbTimer);
  rec.timer = rec.thumbTimer = 0;
  if (rec.unwait) { rec.unwait(); rec.unwait = null; }
  observer.unobserve(rec.img);
  pump();
}

function again(rec, delay) {
  clearTimeout(rec.timer);
  rec.timer = setTimeout(() => {
    rec.timer = 0;
    if (document.hidden) return; // 等頁面回到前景的訊號
    if (!rec.retry.failed) MR.noteRetry(rec.retry, Date.now());
    want(rec);
  }, delay);
}

/** 外面的訊號（回到前景、重新連上、電腦上線）：再試一次；圖已經不在頁面上就不等了 */
function signal(rec) {
  if (!rec.img.isConnected) {
    if (rec.unwait) { rec.unwait(); rec.unwait = null; }
    return;
  }
  if (!document.hidden) want(rec);
}

function failed(rec) {
  rec.probe = null;
  queue.finish(rec);
  pump();
  const step = MR.onMediaError(rec.retry, Date.now());
  const detail = MR.describeMediaError({ hidden: document.hidden, online: navigator.onLine, attempt: rec.retry.attempt, willRetry: step.kind === 'retry' })
    + (rec.hasThumb ? '、先顯示縮圖' : '');
  if (step.kind === 'retry') {
    if (step.first) report('img', rec.url, detail, null);
    again(rec, step.delay);
  } else if (!rec.hasThumb) {
    // 縮圖也沒有：交回原本的流程（顯示破圖與替代文字，mediaretry.js 之後照樣等訊號重試）
    release(rec);
    rec.phase = 'handed';
    rec.img.src = rec.url;
    return;
  } else if (step.first) {
    askWhy(rec.url).then((why) => report('img', rec.url, why ? detail + '、' + why : detail, MR.FINAL_NOTE));
    again(rec, MR.LATE_RETRY_MS);
  }
  if (!rec.unwait) rec.unwait = awaitSignal({ signal: () => signal(rec) });
}

/**
 * 圖片的 error（errorreport.js 先問這裡）：是我們先放的縮圖載不到就收下（回 true）——不顯示破圖，維持「載入中」的框、直接改載清楚的
 */
export function handleThumbError(img) {
  const rec = recs.get(img);
  if (!rec || rec.phase !== 'thumb') return false;
  if (rec.thumbFailed) return true;
  rec.settled = rec.thumbFailed = true;
  report('img', rec.thumb, '縮圖載入不到，改載清楚的', null);
  // 這個 error 事件還要走到圖片自己的監聽（util.fadeInImg 拿掉載入中的樣子），之後才改
  setTimeout(() => {
    if (rec.phase !== 'thumb' || rec.hasThumb) return;
    img.removeAttribute('src');
    img.classList.add('fx-img');
  }, 0);
  want(rec);
  return true;
}
