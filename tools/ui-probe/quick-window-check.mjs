// 在真的 app（WebView2、真的 Windows 視窗）裡驗證臨時對話的獨立視窗（2026-12-30）：把面板上的那一則移過去、再開一個、釘在最上層、
// 關掉主視窗照樣留著、位置記得、不縮到系統匣時關掉最後一個視窗就結束 app、換版（交棒）後開回來。
// 獨立資料根、探針模式：不找 CLI、不送訊息、沒有可用的帳戶（所以用種好的兩則留著的臨時對話；空的新視窗顯示「沒有可用的帳戶」）。
// 跑的時候桌面會出現測試 app 的視窗，不要操作；結束以 PID 收掉整棵樹。
// 用法：先建置 Release，再於 tools/ui-probe 執行 node quick-window-check.mjs [建置輸出的資料夾]
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import net from 'node:net';
import { fileURLToPath } from 'node:url';
import { spawn, spawnSync } from 'node:child_process';
import { childEnv } from '../hub-e2e/lib/child-env.mjs';
import { appEnv, appArgs } from '../hub-e2e/lib/real-exe-rules.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const built = path.resolve(process.argv[2] || path.join(here, '../../src/Myriagent/bin/Release/net10.0-windows/win-x64'));
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'myriagent-quickwin-'));
const bin = path.join(work, 'bin'), data = path.join(work, 'data');
const dirs = { probeDir: path.join(work, 'probe'), claudeConfigDir: path.join(work, 'claude'), codexHome: path.join(work, 'codex') };
for (const d of [...Object.values(dirs), data]) fs.mkdirSync(d);
fs.cpSync(built, bin, { recursive: true });
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const until = async (fn, ms = 15000, step = 200) => { const end = Date.now() + ms; for (;;) { const v = await Promise.resolve().then(fn).catch(() => null); if (v) return v; if (Date.now() > end) return null; await sleep(step); } };

// 兩則留著的臨時對話
const A = 'a'.repeat(32), B = 'b'.repeat(32);
for (const [id, title] of [[A, '今天適合穿什麼'], [B, '明天要帶傘嗎']]) {
  const dir = path.join(data, 'conversations', id);
  fs.mkdirSync(dir, { recursive: true });
  const at = new Date().toISOString();
  fs.writeFileSync(path.join(dir, 'meta.json'), JSON.stringify({ Id: id, Title: title, AccountId: 'local-claude', Provider: 'Claude', SessionId: '00000000-0000-4000-8000-000000000001', SessionStarted: true, Ephemeral: true, CreatedAt: at, UpdatedAt: at, SyncPolicy: 'localOnly' }));
  fs.writeFileSync(path.join(dir, 'items.json'), JSON.stringify([{ Id: id.slice(0, 31) + '1', Kind: 'User', Text: title, CreatedAt: at }, { Id: id.slice(0, 31) + '2', Kind: 'Assistant', Text: '這是「' + title + '」的回答。', CreatedAt: at }]));
}

/** 這個程序的頂層視窗：標題、看不看得到、位置、是不是最上層 */
const WINDOWS_PS = path.join(work, 'windows.ps1');
fs.writeFileSync(WINDOWS_PS, `param([int]$ProcId, [string]$Close = '')
Add-Type @'
using System; using System.Text; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class W {
  public delegate bool P(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(P p, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint id);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out R r);
  [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  public struct R { public int L, T, Rt, B; }
  public static List<string> List(uint pid) {
    var o = new List<string>();
    EnumWindows((h, l) => { uint id; GetWindowThreadProcessId(h, out id); if (id != pid) return true;
      var t = new StringBuilder(300); GetWindowText(h, t, 300); var c = new StringBuilder(200); GetClassName(h, c, 200);
      if (t.Length == 0 || !c.ToString().StartsWith("WindowsForms")) return true;
      R r; GetWindowRect(h, out r);
      o.Add("{\\"h\\":" + h.ToInt64() + ",\\"visible\\":" + (IsWindowVisible(h) ? "true" : "false") + ",\\"top\\":" + ((GetWindowLong(h, -20) & 8) != 0 ? "true" : "false") + ",\\"x\\":" + r.L + ",\\"y\\":" + r.T + ",\\"w\\":" + (r.Rt - r.L) + ",\\"hh\\":" + (r.B - r.T) + ",\\"title\\":\\"" + t.ToString().Replace("\\\\", "").Replace("\\"", "") + "\\"}"); return true; }, IntPtr.Zero);
    return o; }
}
'@
[void][W]::SetProcessDPIAware()
[Console]::OutputEncoding = [Text.Encoding]::UTF8
if ($Close) { [void][W]::PostMessage([IntPtr][long]$Close, 0x0112, [IntPtr]0xF060, [IntPtr]::Zero) } else { '[' + ([W]::List($ProcId) -join ',') + ']' }
`);
const ps = (...args) => spawnSync('pwsh', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', WINDOWS_PS, ...args], { encoding: 'utf8', windowsHide: true }).stdout;
const windowsOf = (pid) => JSON.parse(ps('-ProcId', String(pid)) || '[]').filter((w) => w.visible && w.title.startsWith('Clode Myriagent'));
const closeWindow = (w) => ps('-ProcId', '0', '-Close', String(w.h)); // 同使用者按 X（SC_CLOSE）

async function cdp(port, pick) {
  const list = await (await fetch('http://127.0.0.1:' + port + '/json/list', { signal: AbortSignal.timeout(3000) })).json();
  const t = list.filter((x) => x.type === 'page' && x.url.startsWith('https://myriagent.local/')).find(pick);
  if (!t) return null;
  const ws = new WebSocket(t.webSocketDebuggerUrl);
  await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
  let seq = 0;
  const wait = new Map();
  ws.onmessage = (e) => { const m = JSON.parse(e.data); const w = wait.get(m.id); if (w) { wait.delete(m.id); w(m); } };
  const call = (method, params) => new Promise((resolve) => { const id = ++seq; wait.set(id, resolve); ws.send(JSON.stringify({ id, method, params })); });
  return {
    id: t.id, close: () => ws.close(),
    eval: async (expression) => (await call('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true })).result?.result?.value,
    shot: async (name) => { const r = await call('Page.captureScreenshot', { format: 'png' }); fs.writeFileSync(path.join(work, name), Buffer.from(r.result.data, 'base64')); },
  };
}
const LOOK = `(() => { const q = document.querySelector('.qc.win'); if (!q) return null; const c = q.querySelector('.conv:not(.loading)');
  return { id: c ? c.dataset.conv : null, text: c ? c.querySelector('.cinput').value : null, items: c ? c.querySelectorAll('.it').length : 0, pin: q.querySelector('[data-field="quickPin"]').getAttribute('aria-pressed'),
    none: (() => { const e = q.querySelector('[data-field="quickEmpty"]'); return !!e && !e.hidden; })(), title: document.title, w: innerWidth, h: innerHeight, focus: document.hasFocus() }; })()`;

const result = { work, checks: {}, details: {} };
const check = (name, ok, detail) => { result.checks[name] = !!ok; result.details[name] = detail; console.log((ok ? '[通過] ' : '[失敗] ') + name + ' ' + JSON.stringify(detail)); };
let app = null;
async function start() {
  const s = net.createServer();
  await new Promise((r) => s.listen(0, '127.0.0.1', r));
  const port = s.address().port;
  await new Promise((r) => s.close(r));
  fs.rmSync(path.join(dirs.probeDir, 'report.json'), { force: true });
  const env = appEnv(childEnv(), dirs);
  env.WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--remote-debugging-port=' + port;
  app = spawn(path.join(bin, 'Myriagent.exe'), appArgs(data), { env, windowsHide: false, stdio: 'ignore' });
  app.ended = false;
  app.once('exit', () => { app.ended = true; });
  if (!(await until(() => fs.existsSync(path.join(dirs.probeDir, 'report.json')) || app.ended, 120000)) || app.ended) throw new Error('測試 app 沒有啟動完成');
  return { pid: app.pid, port };
}
const kill = () => { if (app && !app.ended) spawnSync('taskkill.exe', ['/PID', String(app.pid), '/T', '/F'], { windowsHide: true, stdio: 'ignore' }); };
const isMain = (t) => !t.url.includes('mode=popout');
const settings = () => JSON.parse(fs.readFileSync(path.join(data, 'settings.json'), 'utf8').replace(/^\uFEFF/, ''));

try {
  const one = await start();
  const main = await cdp(one.port, isMain);
  const post = (page, m) => page.eval(`window.chrome.webview.postMessage(${JSON.stringify(m)})`);
  const before = windowsOf(one.pid);
  await post(main, { cmd: 'quickChatWindow', conversationId: A, text: '還沒送出的字' });
  const w1 = await until(() => cdp(one.port, (t) => t.url.includes('quick=1')));
  const s1 = await until(async () => { const v = await w1.eval(LOOK); return v && v.id && v.text ? v : null; });
  const afterOne = windowsOf(one.pid);
  check('moved', !!s1 && s1.id === A && s1.text === '還沒送出的字' && s1.items >= 2 && !s1.none && s1.title === 'Clode Myriagent － 今天適合穿什麼' && afterOne.length === before.length + 1, { s1, before, afterOne });
  await w1.shot('moved.png');

  await post(w1, { cmd: 'quickChatWindow', conversationId: null });
  const w2 = await until(() => cdp(one.port, (t) => t.url.includes('quick=1') && t.id !== w1.id));
  const s2 = await until(async () => { const v = await w2.eval(LOOK); return v && v.none ? v : null; });
  const both = windowsOf(one.pid).filter((w) => !before.some((b) => b.h === w.h));
  const [p, q] = both;
  const apart = both.length === 2 && (p.x + p.w <= q.x || q.x + q.w <= p.x || (p.x !== q.x && p.y !== q.y));
  check('second', !!s2 && s2.none && apart && both[0].w === both[1].w, { s2, both });

  await w1.eval(`document.querySelector('[data-field="quickPin"]').click()`);
  const first = afterOne.find((w) => !before.some((b) => b.h === w.h));
  const pinned = await until(() => { const w = windowsOf(one.pid).find((x) => x.h === first.h); return w && w.top ? w : null; }, 5000);
  const others = windowsOf(one.pid).filter((w) => w.h !== first.h);
  check('pin', !!pinned && others.every((w) => !w.top) && (await w1.eval(LOOK)).pin === 'true', { pinned, others });

  // 重新載入網頁：接著用同一則
  await w1.eval('location.reload()');
  const back = await until(async () => { const w = await cdp(one.port, (t) => t.id === w1.id); const v = w && await w.eval(LOOK); if (w) w.close(); return v && v.id ? v : null; });
  check('reload', !!back && back.id === A && back.pin === 'true', { back });

  // 關掉主視窗（使用者按 X）：獨立視窗照樣在
  for (const w of before) closeWindow(w);
  const alone = await until(() => { const w = windowsOf(one.pid); return w.length === 2 && w.every((x) => both.some((b) => b.h === x.h)) ? w : null; }, 6000);
  await sleep(1500);
  check('mainClosed', !!alone && !app.ended && windowsOf(one.pid).length === 2, { alone, now: windowsOf(one.pid), ended: app.ended });

  // 關掉獨立視窗：位置與釘選記下來；縮到系統匣是開的，所以 app 還在
  for (const w of alone || []) if (w.h !== first.h) closeWindow(w);
  await until(() => windowsOf(one.pid).length === 1, 5000);
  closeWindow(first);
  const none = await until(() => windowsOf(one.pid).length === 0, 5000);
  const saved = await until(() => settings().QuickWindow || null, 40000, 500);
  check('remember', !!none && !app.ended && !!saved && saved.X === first.x && saved.Y === first.y && saved.Width === first.w && saved.Height === first.hh && settings().QuickWindowTopMost === true, { saved, first, top: settings().QuickWindowTopMost, ended: app.ended });
  kill();
  await until(() => app.ended, 10000);

  // 再開一次：新的獨立視窗開在記得的位置、照樣釘著；不縮到系統匣時，主視窗關掉後它還在，再關掉它就結束 app
  const st = settings();
  st.CloseToTray = false;
  fs.writeFileSync(path.join(data, 'settings.json'), JSON.stringify(st));
  const two = await start();
  const main2 = await cdp(two.port, isMain);
  const before2 = windowsOf(two.pid);
  await post(main2, { cmd: 'quickChatWindow', conversationId: B });
  const again = await until(() => { const w = windowsOf(two.pid).filter((x) => !before2.some((b) => b.h === x.h)); return w.length === 1 && w[0].title.includes('明天要帶傘嗎') ? w[0] : null; });
  check('samePlace', !!again && again.x === first.x && again.y === first.y && again.w === first.w && again.hh === first.hh && again.top, { again, first });
  for (const w of before2) closeWindow(w);
  await sleep(2500);
  const kept = windowsOf(two.pid);
  const alive = !app.ended;
  if (again) closeWindow(again);
  const ended = await until(() => app.ended, 20000);
  check('lastWindowExits', alive && kept.length === 1 && kept[0].h === again.h && !!ended, { kept, alive, ended: app.ended });
} catch (e) {
  result.fatal = String(e.stack || e);
} finally {
  kill();
  const ok = !result.fatal && Object.values(result.checks).every(Boolean);
  fs.writeFileSync(path.join(work, 'result.json'), JSON.stringify(result, null, 2));
  console.log(JSON.stringify({ work, allPassed: ok, checks: result.checks, fatal: result.fatal || null }, null, 2));
  process.exit(ok ? 0 : 1);
}
