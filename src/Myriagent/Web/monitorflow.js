// 電腦狀態面板的資料流（2026-12-18 使用者要求：電腦之間、電腦與 Hub 之間有傳輸時畫出流向，要看起來很快、但不可以吃掉太多計算資源；
// 四種樣式裡先上線的是「脈衝光束」，同一天使用者改選「卡片內的連線列」）。每張在線的卡片在標題下面多一列：左邊是這張卡片（Hub 的卡片是「電腦」）、
// 右邊是對象（Hub；電腦之間的傳輸佔大半時是那一台：「→ 名稱」「← 名稱」），中間上下兩條線道——上面往右（電腦→Hub，粉紅）、下面往左（Hub→電腦，藍），
// 電腦之間經 Hub 轉送的是琥珀色；Hub 的卡片是各台的合計。有傳輸的線道上一串彗星連續往前流，量越大越快、越密、越亮。
// 資料是 deviceStats.flows（伺服器量的每秒位元組；面板自己的狀態往來已經扣掉，所以沒有傳輸時這裡完全靜止）；算法在 monitorrules.js 的「資料流」。
//
// 面板一直開著、每一筆傳輸都會走到這裡，成本要壓在合成器上：
// - 一條線道（.mon-link-lane）是一個裁切框，有傳輸時裡面放一條光束帶（.mon-link-strip）：帶子的背景畫了幾顆彗星、每隔 FLOW_PERIOD 重複，
//   以一個無限循環、只動 transform 的 Web Animations 往前走一個週期。彗星怎麼流都是合成器在跑，主執行緒只在量變了的時候（每秒一則 deviceStats）
//   改倍速（updatePlaybackRate：位置接著走、不跳）或換一張密一點的背景。
//   （脈衝光束的第一版是每一發各開一個有限長度的動畫：動畫的開始與結束一直增減合成圖層，傳輸量大時主執行緒的耗用明顯變多。）
// - 沒有傳輸時什麼都沒有：線道沒有量了留 FLOW_LINGER_MS 再淡出、移除（動畫取消、帶子拿掉），沒有計時器、沒有動畫、沒有合成圖層；
//   列本身（兩條細線與兩邊的字）是靜態的。
// - 不能播（面板藏起來、減少動態、關掉動態效果、頁面看不到、視窗沒有焦點——同 monitor.js 的 canTween）與捲出面板的卡片：帶子拿掉，
//   有傳輸的線道只把細線換成那個顏色（.on）當狀態指示。沒有版面的元素上的動畫合成器接不了、會退回主執行緒每一格推進，所以藏起來時一定要取消。
// - 不量版面：線道的位置與長度都交給 CSS（帶子比線道長一個週期），右邊的字換了、卡片變寬變窄都不必重算。
// - 圖層：每條在流的線道一層。線道的容器（.mon-link-lanes）排在卡片的角框（.mon-dev::after，z-index 1）上面：
//   畫在會動的圖層後面又疊到它的元素會被升成合成圖層，角框蓋著整張卡片，不排上去每張有傳輸的卡片就多一層。
import { h } from './util.js';
import { wakeAt, cancelWake } from './fxclock.js';
import * as R from './monitorrules.js';

const HUB = 'hub';
const FADE_IN_MS = 200;
const FADE_OUT_MS = 260;
/** 倍速差這麼多才改：每改一次合成器要重新接手一次，量小幅起伏時不跟著動 */
const RATE_STEP = 0.03;

let canTween = () => false;
/** 卡片的鍵（Hub 的是 'hub'）→ 那張卡片的連線列（createLink 的回傳）；只有畫著連線列的卡片 */
let links = new Map();
/** 裝置 id → 顯示名稱（連線列右邊寫對象用；這台是「這台」） */
let names = new Map();
let ownId = null;
let rowsSig = null;
let flows = null;
let flowsAt = -Infinity;
/** '方向|密度' → 帶子的背景 */
const stripStyles = new Map();

const keyOf = (id) => {
  const key = id === ownId ? 'self' : id;
  return key !== HUB && links.has(key) ? key : null;
};
const nameOf = (id) => names.get(id) || null;

/** opts：{ canTween（能不能播動畫） } */
export function initFlow(opts) {
  canTween = opts.canTween;
}

/**
 * 一張卡片的連線列（monitor.js 的 createCard 建卡片時叫；放在卡片標題與副標的下面）。回的物件由 monitor.js 留著、之後經 syncRows 的 linkOf 交回來；
 * card（那張卡片的元素：看它有沒有捲出面板）由 monitor.js 填
 */
export function createLink(hubCard) {
  const lane = (dir) => ({ dir, el: h('i', { class: 'mon-link-lane', dataset: { dir } }), tone: null, on: false, strip: null, anim: null, fade: null,
    density: 0, rate: NaN, applied: NaN, liveUntil: 0, stripUntil: 0, goneAt: 0 });
  const up = lane('up'), down = lane('down');
  const peer = h('span', { class: 'mon-link-peer', text: 'Hub' });
  const el = h('div', { class: 'mon-link', role: 'img' },
    h('span', { class: 'mon-link-k', text: hubCard ? '電腦' : '傳輸' }), h('span', { class: 'mon-link-lanes', 'aria-hidden': 'true' }, up.el, down.el), peer);
  return { el, hub: !!hubCard, up, down, peer, card: null, label: 'Hub', labelUntil: 0, tip: null };
}

/**
 * 清單畫完之後（monitor.js 的 render；每秒都會叫，沒變就什麼都不做）：rows 是 buildRows 的結果、linkOf(key) 是那一列卡片的連線列
 * （沒有畫連線列的——離線、未配對——回 null）、own 是這台的裝置 id（瀏覽器版是 null）
 */
export function syncRows(rows, linkOf, own) {
  const next = new Map(), nextNames = new Map();
  let sig = own || '';
  for (const r of rows) {
    const link = linkOf(r.key);
    if (r.id) nextNames.set(r.id, r.self ? '這台' : r.name);
    sig += '|' + r.key + (link ? '+' : '-') + (r.self ? '' : r.name);
    if (link) next.set(r.hub ? HUB : r.key, link);
  }
  if (sig === rowsSig) return;
  rowsSig = sig;
  const kept = new Set(next.values());
  for (const link of links.values()) if (!kept.has(link)) resetLink(link);
  links = next;
  names = nextNames;
  ownId = own || null;
  run(performance.now(), false);
}

/** 宿主的 deviceStats.flows（monitorrules.normalizeFlows 整理過；沒有是 null）；now 是 performance.now() */
export function setFlows(v, now) {
  flows = v;
  flowsAt = now;
  run(now, true);
}

/** 面板顯示／隱藏、動態效果的設定、視窗有沒有焦點、卡片捲進捲出面板變了：能播就接著播、不能播就收掉 */
export function refresh() {
  if (!links.size) return;
  run(performance.now(), false);
}

function run(now, fresh) {
  const next = apply(now, fresh);
  if (next < Infinity) wakeAt(sweep, next);
  else cancelWake(sweep);
}

/** 到期的事（線道留夠久了要淡出、淡完要移除、右邊的對象要改回 Hub、宿主太久沒有新的資料）：fxclock 在那一格叫 */
function sweep(now) {
  const next = apply(now, false);
  return next < Infinity ? next : undefined;
}

/**
 * 對帳：依目前的 flows、能不能播，建立、調整、收掉每條線道的帶子，細線的顏色、右邊的對象與提示文字跟著換。
 * fresh＝這次是新的一筆資料（倍速才往目標走一步）。回下一次要再看的時刻（沒有就 Infinity）。不讀版面
 */
function apply(now, fresh) {
  if (!links.size) return Infinity;
  if (flows && now - flowsAt > R.FLOW_STALE_MS) flows = null;
  const cards = R.flowCards(flows, keyOf, links.has(HUB) ? HUB : null);
  const play = canTween();
  let next = flows ? flowsAt + R.FLOW_STALE_MS + 1 : Infinity;
  for (const [key, link] of links) {
    const c = cards.get(key) || null;
    const seen = play && !!link.card && link.card._monSeen !== false;
    for (const dir of R.FLOW_DIRS) next = Math.min(next, stepLane(link[dir], c ? c[dir] : null, key + ':' + dir, seen, now, fresh));
    next = Math.min(next, describe(link, c, now));
  }
  return next;
}

/** 一條線道：want 是 flowCards 給的 { level, tone, play }（沒有量是 null）、seen＝現在能不能畫帶子。回下一次要再看的時刻 */
function stepLane(lane, want, id, seen, now, fresh) {
  if (want) {
    lane.liveUntil = now + R.FLOW_LINGER_MS;
    if (lane.tone !== want.tone) { lane.tone = want.tone; lane.el.dataset.tone = want.tone; }
  }
  const on = now < lane.liveUntil;
  if (lane.on !== on) { lane.on = on; lane.el.classList.toggle('on', on); }
  const next = on ? lane.liveUntil : Infinity;
  if (!seen) { dropStrip(lane); return next; }
  if (want && want.play) {
    lane.stripUntil = lane.liveUntil;
    const target = R.flowPlayback(want.level);
    if (!lane.strip) startStrip(lane, want, id, target);
    else {
      if (lane.goneAt) {
        // 正在淡出又有量了：從淡到一半的地方亮回來
        lane.goneAt = 0;
        try { lane.fade.reverse(); } catch { lane.fade.cancel(); }
      }
      paint(lane, R.flowDensity(want.level, lane.density));
      if (fresh) lane.rate = R.easeRate(lane.rate, target);
      if (Math.abs(lane.rate - lane.applied) >= RATE_STEP) {
        lane.applied = lane.rate;
        lane.anim.updatePlaybackRate(lane.applied);
      }
    }
    return next;
  }
  if (!lane.strip) return next;
  if (lane.goneAt && now >= lane.goneAt) { dropStrip(lane); return next; }
  if (!lane.goneAt && now >= lane.stripUntil) {
    if (lane.fade) lane.fade.cancel();
    lane.fade = lane.strip.animate([{ opacity: R.flowBrightness(lane.density) }, { opacity: 0 }], { duration: FADE_OUT_MS, easing: 'ease-in', fill: 'forwards' });
    lane.goneAt = now + FADE_OUT_MS + 20;
  }
  return Math.min(next, lane.goneAt || lane.stripUntil);
}

function startStrip(lane, want, id, target) {
  const P = R.FLOW_PERIOD, up = lane.dir === 'up';
  const strip = lane.strip = h('i', { class: 'mon-link-strip' });
  // 帶子比線道長一個週期：往右流的往左多出一個週期、走一圈剛好往右移一個週期（往左流的反過來）
  strip.style.width = 'calc(100% + ' + P + 'px)';
  if (up) strip.style.left = -P + 'px';
  lane.density = 0;
  paint(lane, R.flowDensity(want.level));
  lane.el.append(strip);
  lane.anim = strip.animate([{ transform: 'translateX(0)' }, { transform: 'translateX(' + (up ? P : -P) + 'px)' }], { duration: R.FLOW_LOOP_MS, iterations: Infinity });
  lane.rate = lane.applied = target;
  lane.anim.playbackRate = target;
  // 起點明確給：現在就在帶子上自己的那個位置（各條線道不一樣，才不會齊步走）；不靠「等合成器回報開始的時刻」——主執行緒忙的時候要等好幾個影格
  const tl = document.timeline.currentTime, at = R.flowPhase(id) * R.FLOW_LOOP_MS;
  if (tl !== null) lane.anim.startTime = tl - at / target;
  else lane.anim.currentTime = at;
  lane.goneAt = 0;
  lane.fade = strip.animate([{ opacity: 0 }, { opacity: R.flowBrightness(lane.density) }], { duration: FADE_IN_MS, easing: 'ease-out' });
}

/** 帶子的背景：密度變了才換（那一層重畫一次） */
function paint(lane, density) {
  if (lane.density === density) return;
  lane.density = density;
  const id = lane.dir + '|' + density;
  let s = stripStyles.get(id);
  if (!s) stripStyles.set(id, s = R.flowStripStyle(lane.dir, density));
  const st = lane.strip.style;
  st.backgroundImage = s.image;
  st.backgroundSize = s.size;
  st.opacity = R.flowBrightness(density);
}

function dropStrip(lane) {
  if (!lane.strip) return;
  lane.anim.cancel();
  if (lane.fade) lane.fade.cancel();
  lane.strip.remove();
  lane.strip = lane.anim = lane.fade = null;
  lane.goneAt = 0;
  lane.density = 0;
}

/** 這張卡片不再畫連線列（離線、移除）：帶子收掉、細線與字放回沒有傳輸的樣子 */
function resetLink(link) {
  for (const dir of R.FLOW_DIRS) {
    const lane = link[dir];
    dropStrip(lane);
    lane.liveUntil = lane.stripUntil = 0;
    if (lane.on) { lane.on = false; lane.el.classList.remove('on'); }
  }
  link.labelUntil = 0;
  if (link.label !== 'Hub') { link.label = 'Hub'; link.peer.textContent = 'Hub'; }
}

/** 右邊的對象與提示文字（值變了才寫）。對象換成某一台之後留 FLOW_LINGER_MS 才改回 Hub（一陣一陣的傳輸不來回換字）。回下一次要再看的時刻 */
function describe(link, c, now) {
  const want = R.flowPeerLabel(c, nameOf, link.hub);
  if (want !== 'Hub') link.labelUntil = now + R.FLOW_LINGER_MS;
  const text = want !== 'Hub' || now >= link.labelUntil ? want : link.label;
  if (link.label !== text) { link.label = text; link.peer.textContent = text; }
  const tip = R.flowTip(c, nameOf, link.hub);
  if (link.tip !== tip) {
    link.tip = tip;
    link.el.title = tip;
    link.el.setAttribute('aria-label', (link.hub ? 'Hub 的傳輸：' : '傳輸：') + tip.replace(/\n/g, '；'));
  }
  return text !== 'Hub' ? link.labelUntil : Infinity;
}
