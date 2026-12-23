// 實機資料副本（realcopy.ps1）：合成器每張畫面的離屏群組數，與合成圖層的清單（2026-12-23）。
// 兩個數字都是「次數」，不受電腦忙不忙影響，比 GPU 耗時容易判斷一個樣式改動有沒有用：
//   離屏群組（DrawRenderPass ÷ DrawFrame；1＝沒有）：遮罩、濾鏡、或透明度 < 1 又包著會動的子圖層，合成器每張畫面都要先畫到旁邊一份再疊回來
//   圖層：疊在會動的圖層之後才畫的靜態內容各自變成一層（原因 overlap）
// 用法：先讓頁面照平常使用中那樣更新（另一個視窗）：node realcopy-live.mjs 9557 --hold 60 [--web new=../../src/Myriagent/Web]
//   node realcopy-layers.mjs [埠 9557]                          現在的離屏群組數＋可能造成離屏的元素
//   node realcopy-layers.mjs 9557 --try <名稱>=<CSS> …           依序疊上各段 CSS、各量兩次（例：--try "nomask=.mon-seg{mask:none!important}"）
//   node realcopy-layers.mjs 9557 --layers [--css <CSS>]         圖層清單：幾層、面積、掛在哪個元素（偽元素標出宿主）、原因
import { chromium } from 'playwright';

const argv = process.argv.slice(2);
const flag = (name) => { const i = argv.indexOf(name); if (i < 0) return false; argv.splice(i, 1); return true; };
const tries = [];
for (let i = argv.indexOf('--try'); i >= 0; i = argv.indexOf('--try')) { const v = argv.splice(i, 2)[1], k = v.indexOf('='); tries.push({ name: v.slice(0, k), css: v.slice(k + 1) }); }
const ci = argv.indexOf('--css');
const css = ci >= 0 ? argv.splice(ci, 2)[1] : null;
const wantLayers = flag('--layers');
const port = argv[0] || '9557';
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const browser = await chromium.connectOverCDP('http://127.0.0.1:' + port);
const page = browser.contexts().flatMap((c) => c.pages()).find((p) => p.url().includes('myriagent.local/index.html'));
if (!page) throw new Error('找不到 app 的頁面（副本還沒啟動好？）');
const cdp = await page.context().newCDPSession(page);
const setCss = (text) => page.evaluate((t) => {
  document.getElementById('realcopy-layers')?.remove();
  if (!t) return;
  const s = document.createElement('style'); s.id = 'realcopy-layers'; s.textContent = t; document.head.append(s);
}, text);

/** 每張合成畫面幾個離屏群組（扣不掉的那一個是畫面本身） */
async function passes(ms = 350) {
  const events = [];
  const onData = (e) => events.push(...e.value);
  cdp.on('Tracing.dataCollected', onData);
  const done = new Promise((resolve) => cdp.once('Tracing.tracingComplete', resolve));
  await cdp.send('Tracing.start', { transferMode: 'ReportEvents', traceConfig: { includedCategories: ['viz'], excludedCategories: ['*'] } });
  await sleep(ms);
  await cdp.send('Tracing.end');
  await done;
  cdp.off('Tracing.dataCollected', onData);
  const n = (name) => events.filter((e) => e.name === name).length;
  return (n('DirectRenderer::DrawRenderPass') / Math.max(1, n('DirectRenderer::DrawFrame'))).toFixed(1);
}

/** 頁面內：看得到、有會造成離屏的樣式、而且自己或裡面有正在跑的動畫的元素（含偽元素） */
function suspects() {
  const running = new Set(document.getAnimations().filter((a) => a.playState === 'running').map((a) => a.effect && a.effect.target).filter(Boolean));
  const groups = new Map();
  for (const e of document.querySelectorAll('body *')) for (const ps of [null, '::before', '::after']) {
    const c = getComputedStyle(e, ps);
    if (ps && (c.content === 'none' || c.content === 'normal')) continue;
    const why = [];
    if (+c.opacity < 1 && +c.opacity > 0) why.push('opacity');
    if (c.maskImage !== 'none') why.push('mask');
    if (c.filter !== 'none') why.push('filter');
    if (c.backdropFilter && c.backdropFilter !== 'none') why.push('backdrop');
    if (c.mixBlendMode !== 'normal') why.push('blend');
    if (c.clipPath !== 'none') why.push('clip-path');
    if (c.overflow !== 'visible' && parseFloat(c.borderTopLeftRadius) > 0) why.push('radius');
    if (!why.length || !e.checkVisibility({ contentVisibilityAuto: true, visibilityProperty: true })) continue;
    const b = e.getBoundingClientRect();
    if (!b.width || b.bottom < 0 || b.top > innerHeight) continue;
    const inner = !ps && [...running].some((x) => x !== e && e.contains(x)), self = running.has(e);
    if (!inner && !self) continue;
    const name = e.tagName.toLowerCase() + (typeof e.className === 'string' && e.className ? '.' + e.className.split(' ').slice(0, 3).join('.') : '');
    const k = `${name}${ps || ''} [${why.join('+')}]${inner ? ' 裡面有動畫' : ''}${self ? ' 自己在動' : ''}`;
    groups.set(k, (groups.get(k) || 0) + 1);
  }
  return [...groups].sort((a, b) => b[1] - a[1]).map(([k, n]) => `${String(n).padStart(4)}  ${k}`).join('\n');
}

async function layers() {
  const { root } = await cdp.send('DOM.getDocument', { depth: -1, pierce: true });
  const names = new Map();
  const nameOf = (n) => { const i = (n.attributes || []).indexOf('class'); return n.nodeName.toLowerCase() + (i >= 0 ? '.' + n.attributes[i + 1].trim().split(/\s+/).slice(0, 2).join('.') : ''); };
  const walk = (n, host) => {
    const me = n.pseudoType ? host + '::' + n.pseudoType : nameOf(n);
    names.set(n.backendNodeId, me);
    for (const c of [...(n.children || []), ...(n.pseudoElements || [])]) walk(c, me);
    if (n.contentDocument) walk(n.contentDocument, me);
  };
  walk(root, '');
  let last = [];
  cdp.on('LayerTree.layerTreeDidChange', (p) => { if (p.layers && p.layers.some((l) => l.backendNodeId)) last = p.layers; }); // 偶爾整份不帶節點，等下一份
  await cdp.send('LayerTree.enable');
  await sleep(2500);
  const groups = new Map();
  for (const l of last) {
    const c = await cdp.send('LayerTree.compositingReasons', { layerId: l.layerId }).catch(() => ({}));
    const k = `${names.get(l.backendNodeId) || '（新節點）'}  [${(c.compositingReasonIds || []).join(',')}]`;
    const v = groups.get(k) || { n: 0, area: 0 };
    v.n++; v.area += l.width * l.height; groups.set(k, v);
  }
  console.log('圖層', last.length);
  for (const [k, v] of [...groups].sort((a, b) => b[1].n - a[1].n).slice(0, 75)) console.log(String(v.n).padStart(4), (v.area / 1e6).toFixed(2).padStart(6) + ' MP ', k);
}

if (css) { await setCss(css); await sleep(500); }
if (wantLayers) await layers();
else {
  if (!tries.length) console.log(await page.evaluate(suspects));
  console.log('現在'.padEnd(18), await passes(), await passes());
  for (const t of tries) { await setCss(t.css); await sleep(350); console.log(t.name.padEnd(20), await passes(), await passes()); await setCss(null); await sleep(200); }
}
await setCss(null);
process.exit(0);
