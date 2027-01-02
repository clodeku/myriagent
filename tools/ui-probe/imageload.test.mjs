// 燈箱的圖片下載（src/Myriagent/Web/imageload.js）：瀏覽器版串流、斷線從斷掉的位置接著要；桌面一段一段要、超過 8 MB 的圖也是完整的；
// 拒絕與重試、停滯、換張時停下。以假的 fetch 供應內容（Response、ReadableStream、Blob 用 Node 自己的），計時器換成可以推進的。
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const webDir = path.resolve(here, '..', '..', 'src', 'Myriagent', 'Web');
const read = (f) => readFileSync(path.join(webDir, f), 'utf8').replaceAll('\r\n', '\n');
const dataUrl = (s) => 'data:text/javascript;base64,' + Buffer.from(s, 'utf8').toString('base64');
const rulesUrl = dataUrl(read('viewerrules.js'));
const fetchPart = /export (async function fetchMediaPart\([\s\S]*?\n\})\n/.exec(read('hubapi.js'))[1];
/** imageload.js 換掉 import：規則與 hubapi.js 的 fetchMediaPart 是真的那一份，isHub 由測試給 */
async function load(isHub) {
  let s = read('imageload.js');
  for (const [from, to] of [["import { isHub } from './store.js';", 'const isHub = ' + isHub + ';'], ["import { fetchMediaPart } from './hubapi.js';", fetchPart], ["'./viewerrules.js'", JSON.stringify(rulesUrl)]]) {
    assert.ok(s.includes(from), from);
    s = s.replace(from, () => to);
  }
  return import(dataUrl(s + '\n// imageload.test ' + isHub + '\n'));
}
const ORIGIN = 'https://app.test';
globalThis.location = { origin: ORIGIN, href: ORIGIN + '/app/', replaced: [], replace(u) { this.replaced.push(u); } };

// 計時器：只記下來，由測試叫（等待重試、停滯）
const realSetTimeout = globalThis.setTimeout;
let timers = new Map(), nextTimer = 1;
globalThis.setTimeout = (fn, ms) => { const id = nextTimer++; timers.set(id, { fn, ms }); return id; };
globalThis.clearTimeout = (id) => { timers.delete(id); };
const fire = (ms) => { const e = [...timers].find(([, t]) => t.ms === ms); assert.ok(e, '沒有 ' + ms + ' 毫秒的計時器：' + [...timers.values()].map((t) => t.ms)); timers.delete(e[0]); e[1].fn(); };
const settle = () => new Promise((r) => realSetTimeout(r, 5));

const MB = 1024 * 1024;
const content = (n) => { const b = new Uint8Array(n); for (let i = 0; i < n; i++) b[i] = (i * 31 + (i >> 8)) & 255; return b; };
const same = async (src, want) => { const got = new Uint8Array(await (await realFetch(src)).arrayBuffer()); assert.equal(got.length, want.length); assert.equal(Buffer.compare(Buffer.from(got), Buffer.from(want)), 0); };
const realFetch = globalThis.fetch;

/** 假的 fetch：記下每個請求，由測試以 answer 回應（body 的 push／close／fail 一步一步來） */
function fakeFetch() {
  const calls = [];
  globalThis.fetch = (url, opt) => new Promise((resolve, reject) => {
    const c = { url, range: opt.headers.Range || null, signal: opt.signal, reject };
    let ctl = null;
    opt.signal.addEventListener('abort', () => { const e = new DOMException('aborted', 'AbortError'); reject(e); try { ctl && ctl.error(e); } catch { /* 已經收完 */ } });
    c.answer = (status, headers, body) => {
      const stream = status >= 400 ? null : new ReadableStream({ start(x) { ctl = x; } });
      resolve(new Response(stream, { status, headers }));
      c.push = (b) => ctl.enqueue(b);
      c.close = () => ctl.close();
      c.fail = () => ctl.error(new TypeError('network'));
      if (body) { c.push(body); c.close(); }
    };
    calls.push(c);
  });
  timers = new Map();
  return calls;
}

test('哪些網址顯示進度：本站的 /m/；瀏覽器版另有 /f/；這台電腦的檔案、縮圖、別的網站不是', async () => {
  const hub = await load(true), desk = await load(false);
  assert.equal(hub.showsProgress('/m/abc'), true);
  assert.equal(hub.showsProgress('/f/abc'), true);
  assert.equal(desk.showsProgress(ORIGIN + '/m/abc'), true);
  assert.equal(desk.showsProgress(ORIGIN + '/f/abc'), false);
  for (const u of ['/t/abc?s=320', ORIGIN + '/media?path=C%3A%5Ca.png', 'https://other.test/m/abc', 'data:image/png;base64,AA', '', undefined]) {
    assert.equal(hub.showsProgress(u), false, String(u));
    assert.equal(desk.showsProgress(u), false, String(u));
  }
});

test('瀏覽器版：一個請求串流到底，邊收邊回報已收到與總長，收完是 blob: 網址、型別照伺服器的', async () => {
  const { ImageLoads } = await load(true);
  const calls = fakeFetch();
  const seen = [];
  const loads = new ImageLoads((l) => seen.push([l.state, l.phase, l.loaded, l.total]));
  const body = content(3000);
  const l = loads.start('/m/a');
  assert.equal(l.phase, 'wait');
  await settle();
  assert.deepEqual(calls.map((c) => [c.url, c.range]), [['/m/a', null]]);
  calls[0].answer(200, { 'Content-Type': 'image/jpeg', 'Content-Length': '3000' });
  await settle();
  calls[0].push(body.slice(0, 1000));
  await settle();
  assert.deepEqual([l.state, l.phase, l.loaded, l.total], ['loading', 'down', 1000, 3000]);
  calls[0].push(body.slice(1000)); calls[0].close();
  await settle();
  assert.equal(l.state, 'done');
  assert.match(l.src, /^blob:/);
  await same(l.src, body);
  assert.equal((await (await realFetch(l.src)).blob()).type, 'image/jpeg');
  assert.deepEqual(seen[0], ['loading', 'down', 0, 3000], '標頭到了就知道大小');
  assert.equal(loads.start('/m/a'), l, '下載完的用原來那份');
  assert.equal(timers.size, 0, '沒有留下計時器');
});

test('瀏覽器版：中途斷線從斷掉的位置接著要，內容完整；伺服器一次給 8 MB 就再要下一段', async () => {
  const { ImageLoads } = await load(true);
  const calls = fakeFetch();
  const loads = new ImageLoads(() => {});
  const body = content(5000);
  const l = loads.start('/m/a');
  await settle();
  calls[0].answer(200, { 'Content-Type': 'image/png', 'Content-Length': '5000', ETag: '"x"' });
  await settle();
  calls[0].push(body.slice(0, 1200));
  await settle();
  calls[0].fail();
  await settle();
  assert.deepEqual([l.state, l.phase, l.loaded], ['loading', 'retry', 1200]);
  fire(500);
  await settle();
  assert.equal(calls[1].range, 'bytes=1200-');
  calls[1].answer(206, { 'Content-Range': 'bytes 1200-3999/5000', ETag: '"x"' }, body.slice(1200, 4000));
  await settle();
  assert.equal(calls[2].range, 'bytes=4000-');
  calls[2].answer(206, { 'Content-Range': 'bytes 4000-4999/5000', ETag: '"x"', 'Content-Type': 'image/png' }, body.slice(4000));
  await settle();
  assert.equal(l.state, 'done');
  await same(l.src, body);
});

test('接著要時檔案變了、起點不對：接不起來，算失敗（燈箱改成直接載）', async () => {
  const { ImageLoads } = await load(true);
  for (const h of [{ 'Content-Range': 'bytes 100-199/200', ETag: '"new"' }, { 'Content-Range': 'bytes 100-299/300', ETag: '"x"' }, { 'Content-Range': 'bytes 50-199/200', ETag: '"x"' }, {}]) {
    const calls = fakeFetch();
    const loads = new ImageLoads(() => {});
    const l = loads.start('/m/a');
    await settle();
    calls[0].answer(200, { 'Content-Length': '200', ETag: '"x"' });
    await settle();
    calls[0].push(content(100));
    await settle();
    calls[0].fail();
    await settle();
    fire(500);
    await settle();
    calls[1].answer(206, h, content(100));
    await settle();
    assert.equal(l.state, 'failed', JSON.stringify(h));
    assert.equal(calls.length, 2);
  }
});

test('伺服器拒絕（4xx）馬上算失敗；忙碌與逾時（5xx）、連不上等一下再要，連續都不行才放棄；失敗過的可以重新來', async () => {
  const { ImageLoads } = await load(true);
  let calls = fakeFetch();
  let loads = new ImageLoads(() => {});
  let l = loads.start('/m/a');
  await settle();
  calls[0].answer(404, {});
  await settle();
  assert.equal(l.state, 'failed');
  assert.notEqual(loads.start('/m/a'), l);

  calls = fakeFetch();
  loads = new ImageLoads(() => {});
  l = loads.start('/m/b');
  await settle();
  calls[0].answer(503, {});
  await settle();
  assert.equal(l.phase, 'retry');
  fire(500); await settle();
  calls[1].reject(new TypeError('network'));
  await settle();
  fire(1500); await settle();
  calls[2].answer(504, {});
  await settle();
  fire(4000); await settle();
  calls[3].answer(503, {});
  await settle();
  assert.equal(l.state, 'failed');
  assert.equal(calls.length, 4);
});

test('太久沒有收到東西當成斷線，接著要', async () => {
  const { ImageLoads } = await load(true);
  const calls = fakeFetch();
  const loads = new ImageLoads(() => {});
  const body = content(300);
  const l = loads.start('/m/a');
  await settle();
  assert.deepEqual([...timers.values()].map((t) => t.ms), [45000], '還沒開始時等久一點');
  calls[0].answer(200, { 'Content-Length': '300' });
  await settle();
  calls[0].push(body.slice(0, 100));
  await settle();
  assert.deepEqual([...timers.values()].map((t) => t.ms), [15000]);
  fire(15000);
  await settle();
  assert.equal(l.phase, 'retry');
  fire(500); await settle();
  assert.equal(calls[1].range, 'bytes=100-');
  calls[1].answer(206, { 'Content-Range': 'bytes 100-299/300' }, body.slice(100));
  await settle();
  assert.equal(l.state, 'done');
  await same(l.src, body);
});

test('登入失效（401）：到登入頁，不重試', async () => {
  const { ImageLoads } = await load(true);
  const calls = fakeFetch();
  const l = new ImageLoads(() => {}).start('/m/a');
  await settle();
  calls[0].answer(401, {});
  await settle();
  assert.deepEqual(location.replaced, ['/']);
  assert.equal(l.state, 'failed');
});

test('桌面：宿主一次最多給 8 MB，一段一段要到完；第一段就是整張時只要一次', async () => {
  const { ImageLoads } = await load(false);
  const calls = fakeFetch();
  const body = content(20 * MB + 123);
  const l = new ImageLoads(() => {}).start(ORIGIN + '/m/a');
  for (let i = 0; i < 40 && l.state === 'loading'; i++) {
    await settle();
    const c = calls[i];
    if (!c) continue;
    const [, a, b] = /^bytes=(\d+)-(\d+)$/.exec(c.range);
    assert.equal(Number(a), l.loaded);
    const end = Math.min(Number(b), Number(a) + 8 * MB - 1, body.length - 1);
    assert.ok(Number(b) - Number(a) < 8 * MB);
    c.answer(206, { 'Content-Range': `bytes ${a}-${end}/${body.length}`, 'Content-Type': 'image/png' }, body.slice(Number(a), end + 1));
    await settle();
  }
  assert.equal(l.state, 'done');
  assert.ok(calls.length >= 3 && calls.length <= 21, String(calls.length));
  await same(l.src, body);

  const small = fakeFetch();
  const s = new ImageLoads(() => {}).start(ORIGIN + '/m/b');
  await settle();
  assert.equal(small[0].range, 'bytes=0-1048575');
  small[0].answer(206, { 'Content-Range': 'bytes 0-99/100' }, content(100));
  await settle();
  assert.equal(s.state, 'done');
  assert.equal(small.length, 1);
});

test('換張：還在下載的別張停下，下載完的只留前後張；關掉時在途的停下、清掉時放掉 blob', async () => {
  const { ImageLoads } = await load(true);
  const calls = fakeFetch();
  const heard = [];
  const loads = new ImageLoads((l) => heard.push(l.url));
  const a = loads.start('/m/a'), b = loads.start('/m/b'), c = loads.start('/m/c');
  await settle();
  calls[0].answer(200, { 'Content-Length': '3' }, content(3));
  calls[2].answer(200, { 'Content-Length': '3' }, content(3));
  await settle();
  assert.deepEqual([a.state, b.state, c.state], ['done', 'loading', 'done']);
  heard.length = 0;
  loads.focus('/m/d', ['/m/a', '/m/b']);
  assert.equal(calls[1].signal.aborted, true);
  await settle();
  assert.deepEqual(heard, [], '停下的不再回報');
  assert.ok(loads.get('/m/a') && !loads.get('/m/b') && !loads.get('/m/c'));
  await assert.rejects(realFetch(c.src ?? 'blob:nodedata:none'));
  const d = loads.start('/m/d');
  await settle();
  loads.stop();
  assert.equal(calls[3].signal.aborted, true);
  assert.equal(d.state, 'failed');
  assert.ok(loads.get('/m/a'), '關閉的動畫期間圖還在用');
  const src = a.src;
  loads.clear();
  await assert.rejects(realFetch(src));
});
