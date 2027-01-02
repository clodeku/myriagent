// 先放縮圖、看得到才載原圖的純規則（src/Myriagent/Web/imagefirstrules.js）：node --test imagefirstrules.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { OriginalQueue, RecentOriginals, MAX_ORIGINALS, RECENT_MS } from '../../src/Myriagent/Web/imagefirstrules.js';

test('同時最多載幾張：後看到的先載，載完一張補一張', () => {
  const q = new OriginalQueue();
  for (let i = 0; i < 10; i++) q.enter('i' + i);
  assert.deepEqual(q.step(), { start: ['i9', 'i8', 'i7', 'i6'], cancel: [] });
  assert.equal(MAX_ORIGINALS, 4);
  assert.deepEqual(q.step(), { start: [], cancel: [] }, '名額滿了');
  q.finish('i8');
  assert.deepEqual(q.step(), { start: ['i5'], cancel: [] });
});

test('還沒開始就捲走的不載；重複進來只排一次', () => {
  const q = new OriginalQueue(1);
  q.enter('a'); q.enter('b'); q.enter('b'); q.enter('c');
  q.leave('c');
  assert.deepEqual(q.step(), { start: ['b'], cancel: [] });
  q.enter('b');
  assert.equal(q.has('b'), true);
  assert.equal(q.has('c'), false);
  q.finish('b');
  assert.deepEqual(q.step(), { start: ['a'], cancel: [] });
  q.finish('a');
  assert.deepEqual(q.step(), { start: [], cancel: [] });
});

test('正在載而捲走的：沒有人等就讓它載完，有人等就取消讓出名額', () => {
  const q = new OriginalQueue(2);
  q.enter('a'); q.enter('b');
  q.step();
  q.leave('a');
  assert.deepEqual(q.step(), { start: [], cancel: [] }, '沒有人等：繼續載');
  q.enter('c');
  assert.deepEqual(q.step(), { start: ['c'], cancel: ['a'] });
  q.leave('b');
  q.enter('b');
  q.enter('d');
  assert.deepEqual(q.step(), { start: [], cancel: [] }, '又捲回來的不取消');
  q.enter('a');
  q.finish('c');
  assert.deepEqual(q.step(), { start: ['a'], cancel: [] }, '取消過的之後看得到可以再排');
});

test('燈箱開著：正在載的全部取消、不開始新的；關掉之後看得到的接著載', () => {
  const q = new OriginalQueue(2);
  q.enter('a'); q.enter('b'); q.enter('c');
  q.step(); // c、b 在載，a 在等
  q.leave('c'); // 正在載而捲走的
  assert.deepEqual(q.hold().sort(), ['b', 'c']);
  q.enter('d');
  assert.deepEqual(q.step(), { start: [], cancel: [] });
  assert.equal(q.has('c'), false, '捲走的不排回去');
  q.release();
  assert.deepEqual(q.step(), { start: ['d', 'b'], cancel: [] });
  q.finish('d');
  assert.deepEqual(q.step(), { start: ['a'], cancel: [] });
});

test('剛載過的原圖在快取的期限內直接用，過了照樣先放縮圖', () => {
  const r = new RecentOriginals();
  r.add('/m/a', 1000);
  assert.equal(r.has('/m/a', 1000 + RECENT_MS - 1), true);
  assert.equal(r.has('/m/a', 1000 + RECENT_MS), false);
  assert.equal(r.has('/m/b', 1000), false);
  for (let i = 0; i < 1000; i++) r.add('/m/x' + i, 2000);
  assert.ok(r.at.size <= 400);
  assert.equal(r.has('/m/a', 1001), false, '太多時丟最早的');
});
