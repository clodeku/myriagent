// 對話框的燈號（宿主的 activity，docs/web-protocol.md；composer.js 的 .ci-leds）用到的純規則：沒有 import、沒有 DOM
// （tools/ui-probe/activityrules.test.mjs 以 data: URL 匯入測試）。燈只在宿主量到真的數字時亮：
// 資料流＝app 與這個對話的 CLI 之間串流的位元組、硬碟＝這個對話的程序樹讀寫的量（扣掉那些串流）、網路＝整台電腦硬體網卡的收送量。
// token 數後面的 CPU 波形（2026-10-26 使用者要求）＝這個對話的程序樹（CLI 與它執行的工具）加上它開出、脫離 CLI 的背景程式的處理器使用率，同工作管理員「處理程序」頁的算法。

/** 燈號：運行、資料流、網路、硬碟（畫面上依這個順序） */
export const LEDS = ['run', 'data', 'net', 'disk'];

/** 燈號的字 */
export const LED_LABEL = { run: '運行', data: '資料', net: '網路', disk: '硬碟' };

/** 一次有動靜燈亮多久：宿主每 250ms 取一次樣，持續有動靜時看起來像硬碟燈在閃 */
export const LED_HOLD_MS = 160;

/** 系統要求減少動態或設定關掉動態效果時亮久一點（連續的動靜看起來是一直亮著，不閃） */
export const LED_HOLD_CALM_MS = 900;

/** 整台電腦的網路：一次取樣收送合計少於這麼多不亮（背景零星的封包） */
export const NET_MIN_BYTES = 1024;

const num = (v) => {
  const n = Number(v);
  return Number.isFinite(n) && n > 0 ? n : 0;
};

/**
 * activity 訊息 → 這個對話各燈這一次要不要亮、每秒多少：data／disk 是這個對話的增量（訊息裡沒有它＝這次沒動靜），net 是整台電腦的
 * （收送分開算速率）。ms 是這次取樣涵蓋的毫秒數
 */
export function ledPulse(message, conversationId) {
  const m = message && typeof message === 'object' ? message : {};
  const ms = Math.max(1, num(m.ms) || 1);
  const list = Array.isArray(m.conversations) ? m.conversations : [];
  const item = list.find((c) => c && c.id === conversationId) || null;
  const rate = (bytes) => (bytes * 1000) / ms;
  const data = item ? num(item.data) : 0;
  const disk = item ? num(item.disk) : 0;
  const rx = m.net ? num(m.net.rx) : 0;
  const tx = m.net ? num(m.net.tx) : 0;
  return {
    data: { on: data > 0, rate: rate(data) },
    disk: { on: disk > 0, rate: rate(disk) },
    net: { on: rx + tx >= NET_MIN_BYTES, rate: rate(rx + tx), rx: rate(rx), tx: rate(tx) },
  };
}

/** 每秒位元組 → 「12.3 KB/s」（1024 進位；100 以上不帶小數） */
export function rateText(bytesPerSec) {
  let v = num(bytesPerSec);
  const units = ['B/s', 'KB/s', 'MB/s', 'GB/s'];
  let i = 0;
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  const text = i === 0 || v >= 100 ? String(Math.round(v)) : v.toFixed(1);
  return text + ' ' + units[i];
}

/** 距離 at 多久（秒）的說法：剛剛、3 秒前、2 分鐘前 */
function agoText(at, now) {
  const s = Math.max(0, Math.round((now - at) / 1000));
  if (s < 1) return '剛剛';
  if (s < 60) return s + ' 秒前';
  return Math.floor(s / 60) + ' 分鐘前';
}

const SOURCE = {
  run: '運行：這個對話正在執行時亮著',
  data: '資料流：app 與這個對話的 CLI 之間串流的資料（模型的回覆、工具的結果、送出的訊息）',
  net: '網路：整台電腦的網路收送（硬體網卡，不分對話）',
  disk: '硬碟：這個對話的程序（CLI 與它執行的工具）讀寫的量，扣掉和 app 之間的串流（Windows 的 I/O 計數器，含工具輸出的管線）',
};

/**
 * 燈的說明（滑過時）：資料從哪裡來，加上最近一次量到的速率與時間。last 是 { rate, at, rx, tx } 或 null（還沒量到過）；
 * run 的 last 是 { running }
 */
export function ledTitle(kind, last, now) {
  const head = SOURCE[kind] || '';
  if (kind === 'run') return head + '\n' + (last && last.running ? '目前：執行中' : '目前：閒置');
  if (!last || !Number.isFinite(last.at)) return head + '\n最近：還沒有動靜';
  const when = '（' + agoText(last.at, now) + '）';
  if (kind === 'net') return head + '\n最近：↓ ' + rateText(last.rx) + '　↑ ' + rateText(last.tx) + when;
  return head + '\n最近：' + rateText(last.rate) + when;
}

// ───── CPU 波形（composer.js 的 .ci-cpu，2026-10-26 使用者選的「極光面積、依負載變色」）─────
// 宿主每次取樣（執行中每 250ms）畫一次 canvas：底部漸隱的填色面積＋頂端亮線，顏色沿著時間依每一格的負載（青 → 綠 → 黃 → 橘 → 紅）。
// 波形是一條一直往左走的帶子（2026-12-23）：canvas 的 transform 是一個不停的線性循環（合成器在跑，速度固定 12px／秒＝一格 3px），
// 收到一格時照帶子走到哪裡決定它的位置（cpuWaveEnter：窗口右邊外面一點，走到時剛好進來）、之後不再動，所以重畫的時機早晚、取樣忽快忽慢畫面都不會跳。
// 以前每一格都取消、重開一段平移：每次重開 Chrome 要多出兩格主執行緒畫面（開始與走完各一），整個視窗每秒多十幾格什麼都沒變的畫面。
// 帶子一圈 CPU_WAVE_PERIOD，canvas 畫兩圈寬；繞回來的前後兩份內容要一樣（composer.js 的 drawCpu 在接縫附近多畫一份，cpuWaveCopies）

/** 看得到幾格：每 250ms 一格＝最近 5.5 秒 */
export const CPU_WAVE_LEN = 22;

/** 一格幾個 CSS 像素（窗口 66px 寬） */
export const CPU_WAVE_STEP = 3;

/** 波形高度（CSS 像素） */
export const CPU_WAVE_HEIGHT = 16;

/** 窗口寬（CSS 像素） */
export const CPU_WAVE_WIN = CPU_WAVE_LEN * CPU_WAVE_STEP;

/** 記幾格：看得到的加上窗口左右各一格與還沒進窗口的一格 */
export const CPU_WAVE_KEEP = CPU_WAVE_LEN + 3;

/** 帶子走的速度（CSS 像素／毫秒）：250 ms 一格 */
export const CPU_WAVE_SPEED = CPU_WAVE_STEP / 250;

/** 帶子一圈多長（CSS 像素）：窗口＋左邊一格＋右邊先畫好的 27px（CPU_STALE_MS 沒有新的一格就收起來，最多走 18px） */
export const CPU_WAVE_PERIOD = CPU_WAVE_WIN + 30;

/** 帶子走一圈多久 */
export const CPU_WAVE_LOOP_MS = CPU_WAVE_PERIOD / CPU_WAVE_SPEED;

/** canvas 的寬度（CSS 像素）：兩圈 */
export const CPU_WAVE_CANVAS = CPU_WAVE_PERIOD * 2;

/** 波形高度的下限（%）：使用率很低時（CLI 在等模型）也矮，不會被自動縮放放大成滿格 */
export const CPU_WAVE_FLOOR = 5;

/** 刻度往下收的速度：尖峰離開波形後每格收 15%，不會一下子全部跳高 */
export const CPU_WAVE_DECAY = 0.85;

/** 多久沒收到這個對話的 CPU 就收起（宿主只量執行中或有背景工作的對話；一輪結束就不再送） */
export const CPU_STALE_MS = 1500;

/** 視窗沒有焦點、或要求減少動態時，最快多久重畫一次（資料照樣每格都記；不平移，一格一格跳） */
export const CPU_SLOW_DRAW_MS = 1000;

/** 負載的顏色（深色主題：亮；淺色主題：深，在白底上看得清楚），由低到高 */
export const CPU_HEAT = {
  dark: ['#22d3ee', '#34d399', '#facc15', '#fb923c', '#f43f5e'],
  light: ['#0e7490', '#047857', '#a16207', '#c2410c', '#be123c'],
};

/** activity 訊息裡這個對話的 CPU 使用率（0～100）；沒有（沒量程序樹）回 null */
export function cpuOf(message, conversationId) {
  const list = message && Array.isArray(message.conversations) ? message.conversations : [];
  const item = list.find((c) => c && c.id === conversationId);
  if (!item || item.cpu === undefined || item.cpu === null) return null;
  const v = Number(item.cpu);
  return Number.isFinite(v) ? Math.min(100, Math.max(0, v)) : null;
}

/** 記一格：新的放最後，超過 keep 格丟掉最舊的（不改原陣列） */
export function pushCpu(history, value, keep = CPU_WAVE_KEEP) {
  const h = Array.isArray(history) ? history.slice(-(keep - 1)) : [];
  h.push(value);
  return h;
}

/** 波形的刻度（滿格是多少 %）：看得到的這幾格的最高值、上一個刻度往下收一點、下限，三者取大 */
export function cpuWaveScale(prevScale, history, len = CPU_WAVE_LEN) {
  const h = Array.isArray(history) ? history.slice(-len) : [];
  const prev = Number.isFinite(prevScale) ? prevScale * CPU_WAVE_DECAY : 0;
  return Math.min(100, Math.max(CPU_WAVE_FLOOR, ...h, prev));
}

/**
 * 帶子走到 offset（px，累計）時收到的一格放在帶子上的哪裡：窗口右緣外「一個取樣間隔」多一點（ms；下一格晚一點點到也不會露出還沒有資料的地方）。
 * 之後位置不再變。間隔突然變短時不排到上一格的前面
 */
export function cpuWaveEnter(offset, ms, prev = null) {
  const v = Number(ms);
  const gap = Math.min(1000, Math.max(120, Number.isFinite(v) && v > 0 ? v : 250));
  const x = offset + CPU_WAVE_WIN + gap * CPU_WAVE_SPEED * 1.15;
  return prev === null ? x : Math.max(x, prev + 0.5);
}

/** 重新排 n 格（帶子剛開始走、不走的時候）：最新的在 last，越舊越往左一格 */
export function cpuWaveLayout(n, last, step = CPU_WAVE_STEP) {
  return Array.from({ length: n }, (_, i) => last - (n - 1 - i) * step);
}

/** 每一格的點：x（帶子上的位置）、v（%）、a（高度 0～1，依刻度）；窗口左邊一格以外的不回（留最靠近的一個，線才接得到左緣） */
export function cpuWavePoints(history, xs, scale, offset = 0, step = CPU_WAVE_STEP) {
  const h = Array.isArray(history) ? history : [];
  const s = scale > 0 ? scale : CPU_WAVE_FLOOR;
  const pts = h.map((v, i) => ({ x: xs[i], v, a: Math.min(1, Math.max(0, v / s)) }));
  let from = 0;
  while (from + 1 < pts.length && pts[from + 1].x <= offset - step) from++;
  return pts.slice(from);
}

/**
 * 這一次重畫要畫哪幾份（每份往右移幾圈）：平常一份；帶子快走完一圈（下一次重畫之前會繞回來）時左邊那一圈也畫，
 * 剛繞回來時右邊那一圈也畫（合成器可能還停在繞回來之前）。at 是在這一圈裡走到哪裡（0～CPU_WAVE_PERIOD）
 */
export function cpuWaveCopies(at) {
  const out = [0];
  if (at >= CPU_WAVE_PERIOD - 24) out.push(-1);
  if (at < 6) out.push(1);
  return out;
}

/** 負載 → 顏色（rgb 字串）：依開根號的比例在 CPU_HEAT 之間內插——多核心的電腦上單一核心滿載只有幾 %，開根號讓低負載也看得出變化 */
export function cpuColor(pct, theme) {
  const stops = CPU_HEAT[theme === 'light' ? 'light' : 'dark'];
  const t = Math.sqrt(Math.min(100, Math.max(0, Number(pct) || 0)) / 100) * (stops.length - 1);
  const i = Math.min(stops.length - 2, Math.floor(t));
  const f = t - i;
  const rgb = (s) => [1, 3, 5].map((k) => parseInt(s.slice(k, k + 2), 16));
  const a = rgb(stops[i]);
  const b = rgb(stops[i + 1]);
  return 'rgb(' + a.map((x, k) => Math.round(x + (b[k] - x) * f)).join(', ') + ')';
}

/** 使用率的字：10% 以下帶一位小數（多核心的電腦上單一核心滿載只有幾 %），以上取整數 */
export function cpuText(pct) {
  const v = Math.min(100, Math.max(0, Number(pct) || 0));
  return (v < 10 ? v.toFixed(1) : String(Math.round(v))) + '%';
}

/** activity 訊息裡這個對話的記憶體（位元組，和 CPU 同一組程序的私人工作集加總）；沒有回 null */
export function memOf(message, conversationId) {
  const list = message && Array.isArray(message.conversations) ? message.conversations : [];
  const item = list.find((c) => c && c.id === conversationId);
  if (!item || item.mem === undefined || item.mem === null) return null;
  const v = Number(item.mem);
  return Number.isFinite(v) && v >= 0 ? v : null;
}

/** 記憶體的字（1024 進位）：1 GB 以下寫整數 MB，10 GB 以下帶一位小數，以上取整數 */
export function memText(bytes) {
  const v = Math.max(0, Number(bytes) || 0);
  const mb = v / 1048576;
  if (Math.round(mb) < 1024) return Math.max(mb > 0 ? 1 : 0, Math.round(mb)) + ' MB';
  const gb = mb / 1024;
  return (gb < 10 ? gb.toFixed(1) : String(Math.round(gb))) + ' GB';
}

/** CPU 與記憶體的說明（滑過時）：量的是什麼、顏色的意思、最近的平均與最高、目前的記憶體 */
export function cpuTitle(history, mem) {
  const h = Array.isArray(history) ? history : [];
  const memLine = Number.isFinite(mem) && mem !== null
    ? '\n記憶體 ' + memText(mem) + '：同一組程序的私人工作集加總（同工作管理員的「記憶體」欄）' : '';
  const head = 'CPU：這個對話的 CLI、子代理、它執行的工具（建置、測試…）與它開出的背景程式用的處理器，佔整台電腦的百分比（同工作管理員「處理程序」頁）；'
    + '模型在雲端思考不算、多個對話共用的建置常駐程序（MSBuild 節點、VBCSCompiler）不算。'
    + '顏色依負載：青、綠是低，黃、橘、紅是高';
  if (!h.length) return head + memLine;
  const avg = h.reduce((a, b) => a + b, 0) / h.length;
  return head + '\n最近 ' + Math.round((h.length * 250) / 1000) + ' 秒：平均 ' + cpuText(avg) + '、最高 ' + cpuText(Math.max(...h)) + memLine;
}
