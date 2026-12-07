// 電腦狀態面板的檔案傳輸（Web/devicefiles.js；2026-11-09）的探針情境：monitor-probe.mjs 的 runMonitor 最後呼叫（node probe.mjs --monitor）。
// 右鍵點 LAB 的卡片開選單 → 瀏覽（deviceBrowse 帶 commandId，假宿主回虛擬根、再回資料夾）→ Shift 連選三個檔 → 下載（deviceFetch → fileRef → peerXferSave → xferProgress）
// → 上傳（選兩個檔 → peerUpload {deviceId} → peerUpload 的結果 → devicePut → commandResult done → deviceStats 的 xfers 存好）。這台只有音量與螢幕、Hub 主機沒有 desk 時沒有選單（有就只有「遠端桌面…」），離線的停用
// → 整個資料夾的下載（Ctrl 選資料夾 → deviceTree → fileTree → deviceFetchMany → fileRefs → peerXferSave 帶 subfolder）與上傳（webkitdirectory → devicePut 帶 subfolder）
import { syncStatus } from './sync-settings.mjs';

const DF_FOLDER = 'D:\\專案\\交付';
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
import fs from 'node:fs';
import { webcrypto } from 'node:crypto';
import os from 'node:os';
import path from 'node:path';

async function until(fn, ms = 4000, step = 40) {
  const t0 = Date.now();
  while (Date.now() - t0 < ms) {
    const v = await fn();
    if (v) return v;
    await sleep(step);
  }
  return null;
}

function dfEntries() {
  const f = (name, size) => ({ name, path: DF_FOLDER + '\\' + name, kind: /\.(png|jpg)$/.test(name) ? 'image' : 'file', size, modified: Date.now() - 3600_000, hidden: false });
  return [{ name: '舊版', path: DF_FOLDER + '\\舊版', kind: 'dir', size: null, modified: null, hidden: false },
    f('規格書.docx', 2_400_000), f('報價單.xlsx', 88_000), f('封面.png', 4_100_000), f('<img src=x onerror=alert(1)>.txt', 12)];
}

const ROOT_ENTRIES = [
  { name: '本機磁碟 (C:)', path: 'C:\\', kind: 'dir', size: null, modified: null, hidden: false },
  { name: '資料 (D:)', path: 'D:\\', kind: 'dir', size: null, modified: null, hidden: false },
  { name: '桌面', path: 'C:\\Users\\lab\\Desktop', kind: 'dir', size: null, modified: null, hidden: false },
];

/** ctx：openApp、closeApp、check、shot、NOW；m：monitor-probe 的 { SELF, LAB, LAYOUT, devices, pumpSetup } */
export async function runDeviceFiles(ctx, vp, m) {
  const { openApp, closeApp, check, shot, NOW } = ctx;
  const remote = { mode: 'desktop', deviceId: m.SELF, devices: m.devices(NOW), sync: Object.assign({}, syncStatus(NOW, 'online'), { peer: true }) };
  const app = await openApp('devfiles-dark', {
    vp, layout: m.LAYOUT, remote,
    hostSetup: (host) => {
      m.pumpSetup({ paired: true })(host);
      const monitorCmd = host.onCmd;
      host.putIds = [];
      host.onCmd = (c, h) => {
        monitorCmd(c, h);
        const done = () => host.send({ type: 'commandResult', commandId: c.commandId, state: 'done' });
        if (c.cmd === 'deviceLayout') {
          // 同步對話框排版（2026-12-07）：那台兩個視窗、四個分頁，其中一個這台看不到
          done();
          const ids = host.conversations.slice(0, 3).map((x) => x.id);
          host.send({ type: 'deviceLayoutState', requestId: c.requestId, error: null, windows: [
            { panes: [{ id: 'p1', tabs: [ids[0], ids[1]], active: ids[0] }, { id: 'p2', tabs: ['ffffffffffffffffffffffffffffffff'], active: null }], focusedPane: 'p1', view: 'chat' },
            { panes: [{ id: 'p1', tabs: [ids[2]], active: ids[2] }] },
          ] });
          return;
        }
        if (c.cmd === 'deviceControl') {
          // 電腦選單的喇叭音量與螢幕（2026-11-17）：其他電腦的帶 commandId，這台的不帶
          if (c.commandId) done();
          host.ctlVolume = c.action === 'audioSet' && c.volume ? Number(c.volume) : host.ctlVolume ?? 40;
          host.send({ type: 'deviceControlState', requestId: c.requestId, action: c.action, volume: c.action === 'screenOff' ? null : host.ctlVolume,
            muted: c.action === 'screenOff' ? null : !!c.mute, error: null });
          return;
        }
        if (c.cmd === 'deviceBrowse' && c.path === '\\\\') {
          // 網路芳鄰的「網路」找不到電腦：帶路徑與 error
          done();
          host.send({ type: 'files', requestId: c.requestId, conversationId: null, path: '\\\\', parent: null, root: null, entries: [], truncated: false,
            error: '沒有找到網路上的電腦（那台的網路探索可能關著）：請在路徑列輸入 \\\\電腦名稱 或 \\\\電腦名稱\\分享名稱' });
        } else if (c.cmd === 'deviceBrowse') {
          done();
          host.send(c.path
            ? { type: 'files', requestId: c.requestId, conversationId: null, path: DF_FOLDER, parent: 'D:\\專案', root: null, entries: dfEntries(), truncated: false, error: null }
            : { type: 'files', requestId: c.requestId, conversationId: null, path: null, parent: null, root: null, entries: ROOT_ENTRIES, truncated: false, error: null });
        } else if (c.cmd === 'deviceFetch') {
          done();
          host.send({ type: 'fileRef', requestId: c.requestId, conversationId: null, url: '/f/' + m.LAB + '-01J9QZ3K8M5R7T2V4W6X8Y0A1B', name: c.path.split('\\').pop(), size: 2_400_000, expiresAt: Date.now() + 7200_000, error: null });
        } else if (c.cmd === 'peerXferSave' && host.slowXfer) {
          // 慢慢下載（2026-11-10 的速度、時間、暫停、背景）：每 200 ms 多 300 KB，暫停時停、繼續時接著、中止回 cancelled
          const x = { id: c.transferId, done: 0, total: 24_000_000, running: true };
          host.slowXfer = x;
          x.timer = setInterval(() => {
            if (!x.running) return;
            x.done = Math.min(x.total, x.done + 300_000);
            host.send({ type: 'xferProgress', transferId: x.id, state: 'running', done: x.done, total: x.total, path: null, name: null, error: null });
          }, 200);
        } else if (c.cmd === 'peerXferPause' && host.slowXfer && host.slowXfer.id === c.transferId) {
          host.slowXfer.running = false;
          host.send({ type: 'xferProgress', transferId: c.transferId, state: 'paused', done: host.slowXfer.done, total: host.slowXfer.total, path: null, name: null, error: null });
        } else if (c.cmd === 'peerXferResume' && host.slowXfer && host.slowXfer.id === c.transferId) {
          host.slowXfer.running = true;
          host.send({ type: 'xferProgress', transferId: c.transferId, state: 'running', done: host.slowXfer.done, total: host.slowXfer.total, path: null, name: null, error: null });
        } else if (c.cmd === 'peerXferCancel' && host.slowXfer && host.slowXfer.id === c.transferId) {
          clearInterval(host.slowXfer.timer);
          host.send({ type: 'xferProgress', transferId: c.transferId, state: 'cancelled', done: host.slowXfer.done, total: host.slowXfer.total, path: null, name: null, error: null });
        } else if (c.cmd === 'peerXferSave') {
          host.send({ type: 'xferProgress', transferId: c.transferId, state: 'running', done: 1_200_000, total: 2_400_000, path: null, name: null, error: null });
          setTimeout(() => host.send({ type: 'xferProgress', transferId: c.transferId, state: 'done', done: 2_400_000, total: 2_400_000, path: 'C:\\Users\\me\\Downloads\\' + c.name, name: c.name, error: null }), 300);
        } else if (c.cmd === 'peerUpload') {
          host.send({ type: 'peerUploadProgress', uploadId: c.uploadId, sent: 50, total: 100 });
          const file = (c.__files || [])[0] || { name: 'x', size: 1 };
          setTimeout(() => host.send({ type: 'peerUpload', uploadId: c.uploadId, status: 201, json: JSON.stringify({ uploadId: c.uploadId, sha256: 'a'.repeat(64), size: file.size }) }), 150);
        } else if (c.cmd === 'deviceTree') {
          done();
          host.send({ type: 'fileTree', requestId: c.requestId, conversationId: null, root: c.path, name: c.path.split('\\').pop(),
            files: [{ path: 'v1.docx', size: 100 }, { path: '圖\\a.png', size: 200 }], dirs: ['圖'], truncated: false, error: null });
        } else if (c.cmd === 'deviceFetchMany') {
          done();
          const rels = JSON.parse(c.pathsJson);
          host.send({ type: 'fileRefs', requestId: c.requestId, conversationId: null, root: c.root, expiresAt: Date.now() + 7200_000,
            refs: rels.map((r, i) => ({ path: r, name: r.split('\\').pop(), size: 100 * (i + 1), url: '/f/' + m.LAB + '-01J9QZ3K8M5R7T2V4W6X8Y0AB' + i })) });
        } else if (c.cmd === 'deskOpen') {
          host.deskSession = c.requestId;
          done();
        } else if (c.cmd === 'devicePut') {
          done();
          host.putIds = host.putIds.concat(c.uploads.map((u) => ({ id: u.uploadId, name: u.name, size: u.size })));
        }
      };
      // 那台接收的進度：送了 devicePut 之後，每則 deviceStats 的 LAB 帶 xfers（第一個同名改名）
      const send = host.send.bind(host);
      host.send = (msg) => {
        // 伺服器那台可以遠端桌面（2026-12-03）：探針後段才讓 hub 帶 desk
        if (msg && msg.type === 'deviceStats' && host.hubDesk && msg.hub) msg = Object.assign({}, msg, { hub: Object.assign({}, msg.hub, { desk: true }) });
        if (msg && msg.type === 'deviceStats' && host.putIds.length) {
          msg = Object.assign({}, msg, {
            devices: msg.devices.map((d) => (d.id === m.LAB
              ? Object.assign({}, d, { xfers: host.putIds.map((x, i) => ({ id: x.id, name: x.name, size: x.size, done: x.size, state: 'saved', saved: i === 0 ? x.name.replace('.', ' (2).') : x.name })) })
              : d)),
          });
        }
        return send(msg);
      };
    },
  });
  const { page, host } = app;
  await until(() => page.evaluate(() => document.querySelectorAll('#monitor .mon-dev[data-state="live"]').length >= 3), 5000);
  const cardSel = (name) => page.evaluate((n) => {
    const cards = Array.from(document.querySelectorAll('#monitor .mon-list > .mon-dev'));
    const i = cards.findIndex((c) => c.querySelector('.mon-name').textContent === n);
    return i < 0 ? null : '#monitor .mon-list > .mon-dev:nth-child(' + (i + 1) + ')';
  }, name);
  const menuItems = () => page.evaluate(() => Array.from(document.querySelectorAll('.menu.df-menu .menu-item')).map((b) => ({ label: b.querySelector('.mi-label').textContent, disabled: b.disabled })));

  // 這台只有喇叭音量與關閉螢幕（2026-11-17）；Hub 主機沒有選單；離線的停用
  await page.click('#monitor .mon-dev[data-self="true"] .mon-name', { button: 'right' });
  const selfMenu = await until(menuItems, 1500);
  await page.keyboard.press('Escape');
  await page.click('#monitor .mon-dev[data-kind="hub"] .mon-name', { button: 'right' });
  const hubMenu = await page.evaluate(() => !!document.querySelector('.menu.df-menu'));
  await page.click((await cardSel('HOME-PC')) + ' .mon-name', { button: 'right' });
  const offline = await until(menuItems, 1500);
  check('devfilesMenuScope', !!selfMenu && selfMenu.map((x) => x.label).join('|') === '喇叭音量…|立即關閉螢幕|回復上一個排版' && !selfMenu[0].disabled
    && selfMenu[2].disabled && !hubMenu && !!offline && offline.length === 6 && offline.every((x) => x.disabled), { selfMenu, hubMenu, offline });
  await page.keyboard.press('Escape');

  await page.click((await cardSel('LAB-WORKSTATION')) + ' .mon-name', { button: 'right' });
  const items = await until(menuItems, 1500);
  check('devfilesMenuItems', !!items && items.map((x) => x.label).join('|') === '瀏覽與下載檔案…|上傳檔案到這台…|遠端桌面…|喇叭音量…|立即關閉螢幕|同步對話框排版到這台…'
    && items.every((x) => !x.disabled), items);
  await shot(page, 'devfiles-menu-dark');
  // 喇叭音量（2026-11-17）：「喇叭音量…」→ audioGet（帶 deviceId、commandId）→ 滑桿顯示那台的音量 → 拖到 70 → audioSet 的 volume 是 "70"
  await page.click('.menu.df-menu .menu-item:has-text("喇叭音量")');
  const vGet = await until(() => host.last('deviceControl', (c) => c.action === 'audioGet'), 2000);
  const vShown = await until(() => page.evaluate(() => {
    const sl = document.querySelector('.dc-dlg .dc-slider');
    return sl && !sl.disabled ? { value: sl.value, label: document.querySelector('.dc-dlg .dc-val').textContent } : null;
  }), 2000);
  await page.evaluate(() => {
    const sl = document.querySelector('.dc-dlg .dc-slider');
    sl.value = '70';
    sl.dispatchEvent(new Event('input', { bubbles: true }));
    sl.dispatchEvent(new Event('change', { bubbles: true }));
  });
  const vSet = await until(() => host.last('deviceControl', (c) => c.action === 'audioSet'), 2000);
  const vAfter = await until(() => page.evaluate(() => (document.querySelector('.dc-dlg .dc-val').textContent === '70%' ? true : null)), 2000);
  await shot(page, 'devfiles-volume-dark');
  check('devfilesVolume', !!vGet && vGet.deviceId === m.LAB && /^[0-9A-Z]{26}$/.test(vGet.commandId || '') && !!vShown && vShown.value === '40' && vShown.label === '40%'
    && !!vSet && vSet.volume === '70' && vSet.deviceId === m.LAB && !!vAfter, { vGet, vShown, vSet, vAfter });
  await page.click('.dc-dlg .dlg-x');
  // 這台：立即關閉螢幕（不帶 deviceId，宿主自己做）→ 成功的提示
  await page.click('#monitor .mon-dev[data-self="true"] .mon-name', { button: 'right' });
  await until(menuItems, 1500);
  await page.click('.menu.df-menu .menu-item:has-text("立即關閉螢幕")');
  const offCmd = await until(() => host.last('deviceControl', (c) => c.action === 'screenOff'), 2000);
  const offToast = await until(() => page.evaluate(() => (Array.from(document.querySelectorAll('.toast')).some((t) => /已關閉「.+」的螢幕/.test(t.textContent)) ? true : null)), 2000);
  check('devfilesScreenOffSelf', !!offCmd && !('deviceId' in offCmd) && !!offToast, { offCmd, offToast });
  // 同步對話框排版到這台（2026-12-07）：讀那台的排版（帶 deviceId、commandId）→ 確認框說幾個視窗、幾個分頁、幾個這台看不到 → 套用送 layoutApply
  await page.click((await cardSel('LAB-WORKSTATION')) + ' .mon-name', { button: 'right' });
  await until(menuItems, 1500);
  await page.click('.menu.df-menu .menu-item:has-text("同步對話框排版")');
  const layCmd = await until(() => host.last('deviceLayout'), 2000);
  const layDlg = await until(() => page.evaluate(() => {
    const d = document.querySelector('.dlg-confirm');
    return d ? { title: d.querySelector('.dlg-title').textContent, msg: d.querySelector('.confirm-msg').textContent, detail: d.querySelector('.confirm-detail').textContent,
      ok: d.querySelector('.btn.primary').textContent } : null;
  }), 3000);
  await shot(page, 'devfiles-layout-confirm-dark');
  if (layDlg) await page.click('.dlg-confirm .btn.primary');
  const layApply = await until(() => host.last('layoutApply'), 2000);
  check('devfilesLayoutSync', !!layCmd && layCmd.deviceId === m.LAB && /^[0-9A-Z]{26}$/.test(layCmd.commandId || '') && !!layDlg && layDlg.title === '同步對話框排版到這台'
    && layDlg.msg === '「LAB-WORKSTATION」目前有 2 個視窗、4 個對話分頁，其中 1 個這台看不到（不會開）。' && layDlg.detail.includes('回復上一個排版') && layDlg.ok === '套用'
    && !!layApply && layApply.source === 'LAB-WORKSTATION' && Array.isArray(layApply.windows) && layApply.windows.length === 2, { layCmd, layDlg, layApply });
  await page.click((await cardSel('LAB-WORKSTATION')) + ' .mon-name', { button: 'right' });
  await until(menuItems, 1500);
  await page.click('.menu.df-menu .menu-item');

  const rootBrowse = await until(() => host.last('deviceBrowse'), 2000);
  check('devfilesBrowseRoot', !!rootBrowse && rootBrowse.deviceId === m.LAB && rootBrowse.path === null && /^[0-9A-Z]{26}$/.test(rootBrowse.commandId || ''), rootBrowse);
  await until(() => page.evaluate(() => document.querySelectorAll('.df-dlg .df-row').length === 3), 2000);
  // 輸入路徑按 Enter 前往（引號、斜線、結尾的斜線都整理掉）
  await page.fill('.df-dlg .df-path', '"d:/專案/交付/"');
  await page.press('.df-dlg .df-path', 'Enter');
  const typed = await until(() => host.last('deviceBrowse', (c) => !!c.path), 2000);
  await until(() => page.evaluate(() => document.querySelectorAll('.df-dlg .df-row').length === 5), 2000);
  const listState = await page.evaluate(() => ({
    names: Array.from(document.querySelectorAll('.df-dlg .df-row .df-name')).map((n) => n.textContent),
    crumbs: Array.from(document.querySelectorAll('.df-dlg .df-crumb')).map((n) => n.textContent),
    img: !!document.querySelector('.df-dlg img'),
  }));
  check('devfilesBrowseFolder', !!typed && typed.path === DF_FOLDER && listState.names[0] === '舊版' && listState.crumbs.join('/') === '磁碟與常用資料夾/D:/專案/交付' && !listState.img,
    { typed, listState });

  // 點第一個檔、Shift 點第三個：三個檔
  const rows = page.locator('.df-dlg .df-row');
  await rows.nth(1).click();
  await rows.nth(3).click({ modifiers: ['Shift'] });
  const sel = await page.evaluate(() => ({
    on: document.querySelectorAll('.df-dlg .df-row.df-on').length,
    info: document.querySelector('.df-dlg .df-sel').textContent,
    btn: document.querySelector('.df-dlg .dlg-foot .btn.primary').textContent,
  }));
  check('devfilesSelectRange', sel.on === 3 && /已選 3 個檔案/.test(sel.info) && sel.btn.includes('下載 3 個檔案'), sel);
  await shot(page, 'devfiles-dialog-dark');
  await page.click('.df-dlg .dlg-foot .btn.primary');
  const fetched = await until(() => host.received.filter((c) => c.cmd === 'deviceFetch').length === 3 && host.received.filter((c) => c.cmd === 'peerXferSave').length === 3, 3000);
  const saves = host.received.filter((c) => c.cmd === 'peerXferSave');
  check('devfilesDownloadFlow', !!fetched && saves.every((c) => c.url.startsWith('/f/') && /^[0-9A-Z]{26}$/.test(c.transferId)), saves);
  const stateTexts = (dir) => page.evaluate((d) => Array.from(document.querySelectorAll('.df-dlg .df-x[data-dir="' + d + '"] .df-x-state')).map((n) => n.textContent), dir);
  const downDone = await until(async () => { const t = await stateTexts('down'); return t.length === 3 && t.every((x) => x === '已下載') ? t : null; }, 3000);
  check('devfilesDownloadDone', !!downDone, await stateTexts('down'));

  // 上傳兩個檔到目前的資料夾
  await page.setInputFiles('.df-dlg input[type=file]:not([webkitdirectory])', [
    { name: '合約.pdf', mimeType: 'application/pdf', buffer: Buffer.alloc(300) },
    { name: '說明.txt', mimeType: 'text/plain', buffer: Buffer.from('hi') },
  ]);
  const puts = await until(() => (host.putIds.length === 2 ? host.received.filter((c) => c.cmd === 'devicePut') : null), 4000);
  const uploads = host.received.filter((c) => c.cmd === 'peerUpload');
  check('devfilesUploadFlow', !!puts && uploads.length === 2 && uploads.every((c) => c.deviceId === m.LAB && !c.conversationId && c.__files.length === 1)
    && puts.every((c) => c.folder === DF_FOLDER && c.uploads.length === 1 && c.uploads[0].sha256.length === 64), { uploads, puts });
  const upDone = await until(async () => { const t = await stateTexts('up'); return t.length === 2 && t.every((x) => /^已存/.test(x)) ? t : null; }, 5000);
  check('devfilesUploadSaved', !!upDone && upDone.includes('已存成「合約 (2).pdf」'), { upDone, now: await stateTexts('up') });
  await shot(page, 'devfiles-transfers-dark');

  // 整個資料夾的下載：Ctrl 點「舊版」選取（直接點是進入），下載 → deviceTree → deviceFetchMany → 各檔 peerXferSave 帶 subfolder
  await rows.nth(0).click({ modifiers: ['Control'] });
  const fsel = await page.evaluate(() => ({
    on: Array.from(document.querySelectorAll('.df-dlg .df-row.df-on .df-name')).map((n) => n.textContent),
    info: document.querySelector('.df-dlg .df-sel').textContent,
    btn: document.querySelector('.df-dlg .dlg-foot .btn.primary').textContent,
  }));
  check('devfilesFolderSelect', fsel.on.join('|') === '舊版' && /已選 1 個資料夾/.test(fsel.info) && fsel.btn.includes('下載 1 個資料夾'), fsel);
  await page.click('.df-dlg .dlg-foot .btn.primary');
  const tree = await until(() => host.last('deviceTree'), 2000);
  const folderSaves = await until(() => { const x = host.received.filter((c) => c.cmd === 'peerXferSave' && c.subfolder); return x.length === 2 ? x : null; }, 3000);
  const many = host.last('deviceFetchMany');
  check('devfilesFolderDownloadFlow', !!tree && tree.path === DF_FOLDER + '\\舊版' && /^[0-9A-Z]{26}$/.test(tree.commandId || '') && !!many
    && JSON.parse(many.pathsJson).join('|') === 'v1.docx|圖\\a.png' && !!folderSaves
    && folderSaves.map((c) => c.subfolder + '/' + c.name).sort().join('|') === '舊版/v1.docx|舊版\\圖/a.png',
    { tree, many, folderSaves });
  const folderRowText = (dir) => page.evaluate((d) => {
    const row = document.querySelector('.df-dlg .df-x[data-kind="folder"][data-dir="' + d + '"]');
    return row ? row.querySelector('.df-x-name').textContent + '：' + row.querySelector('.df-x-state').textContent : null;
  }, dir);
  const fdone = await until(async () => { const t = await folderRowText('down'); return t && t.includes('完成 2 / 2 個檔') ? t : null; }, 3000);
  check('devfilesFolderDownloadDone', !!fdone && fdone.startsWith('舊版：') && (await stateTexts('down')).length === 4, { fdone, rows: await stateTexts('down') });

  // 整個資料夾的上傳：選一個這台的資料夾（webkitdirectory），每個檔帶 subfolder（最上層的資料夾名稱＋相對資料夾）
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'devfiles-'));
  const upRoot = path.join(tmp, '照片');
  fs.mkdirSync(path.join(upRoot, '2024'), { recursive: true });
  fs.writeFileSync(path.join(upRoot, 'a.jpg'), 'aaaa');
  fs.writeFileSync(path.join(upRoot, '2024', 'b.jpg'), 'bb');
  const putsBefore = host.received.filter((c) => c.cmd === 'devicePut').length;
  await page.click('.df-dlg .dlg-foot .btn:not(.primary):not(.df-dest)');
  const upMenu = await until(menuItems, 1500);
  await page.keyboard.press('Escape');
  await page.setInputFiles('.df-dlg input[webkitdirectory]', upRoot);
  const folderPuts = await until(() => { const x = host.received.filter((c) => c.cmd === 'devicePut').slice(putsBefore); return x.length === 2 ? x : null; }, 5000);
  check('devfilesFolderUploadFlow', !!upMenu && upMenu.map((x) => x.label).join('|') === '上傳檔案…|上傳整個資料夾…' && !!folderPuts
    && folderPuts.map((c) => c.subfolder + '/' + c.uploads[0].name).sort().join('|') === '照片/a.jpg|照片\\2024/b.jpg' && folderPuts.every((c) => c.folder === DF_FOLDER),
    { upMenu, folderPuts });
  const fup = await until(async () => { const t = await folderRowText('up'); return t && t.includes('完成 2 / 2 個檔') ? t : null; }, 5000);
  check('devfilesFolderUploadDone', !!fup && fup.startsWith('照片：'), { fup, now: await folderRowText('up') });
  await shot(page, 'devfiles-folders-dark');
  fs.rmSync(tmp, { recursive: true, force: true });

  // 一次上傳很多檔（2026-11-14 使用者回報：手機上傳輸清單的列疊在一起）：列不能被壓扁，清單要能捲動
  await page.setInputFiles('.df-dlg input[type=file]:not([webkitdirectory])',
    Array.from({ length: 24 }, (_, i) => ({ name: 'IMG_' + (7300 + i) + '.jpeg', mimeType: 'image/jpeg', buffer: Buffer.alloc(64) })));
  const manyRows = await until(() => page.evaluate(() => {
    const rows = Array.from(document.querySelectorAll('.df-dlg .df-xfers > .df-x'));
    const list = document.querySelector('.df-dlg .df-xfers');
    return rows.length >= 30 ? { rows: rows.length, minH: Math.min(...rows.map((r) => r.getBoundingClientRect().height)), scroll: list.scrollHeight, client: list.clientHeight } : null;
  }), 4000);
  check('devfilesManyRowsNotSquashed', !!manyRows && manyRows.minH >= 24 && manyRows.scroll > manyRows.client + 100, manyRows);
  await shot(page, 'devfiles-many-dark');

  // 網路芳鄰：「網路」找不到電腦時也切到那一層（路徑列是「網路」、清單是空的、錯誤寫在下方），不能留在上一層
  await page.fill('.df-dlg .df-path', '\\\\');
  await page.press('.df-dlg .df-path', 'Enter');
  const net = await until(() => page.evaluate(() => {
    const crumbs = Array.from(document.querySelectorAll('.df-dlg .df-crumb')).map((n) => n.textContent);
    const err = document.querySelector('.df-dlg .df-status .df-err');
    return crumbs[crumbs.length - 1] === '網路' ? { crumbs, rows: document.querySelectorAll('.df-dlg .df-row').length, err: err ? err.textContent : null,
      upload: document.querySelector('.df-dlg .dlg-foot .btn:not(.primary):not(.df-dest)').disabled } : null;
  }), 2000);
  check('devfilesNetworkEmptyShowsLevel', !!net && net.crumbs.join('/') === '磁碟與常用資料夾/網路' && net.rows === 0 && /網路上的電腦/.test(net.err || '') && net.upload === true, net);
  await shot(page, 'devfiles-network-empty-dark');
  await page.keyboard.press('Escape');
  await until(() => page.evaluate(() => !document.querySelector('.df-dlg')), 2000);

  // 速度、已經過、尚需時間、暫停與繼續、背景執行（2026-11-10 使用者要求）：假宿主慢慢回報一個下載的進度
  host.slowXfer = true;
  await page.click((await cardSel('LAB-WORKSTATION')) + ' .mon-name', { button: 'right' });
  const menu2 = await until(menuItems, 1500);
  await page.click('.menu.df-menu .menu-item');
  await until(() => page.evaluate(() => document.querySelectorAll('.df-dlg .df-row').length === 3), 2000);
  await page.fill('.df-dlg .df-path', 'D:\專案\交付');
  await page.press('.df-dlg .df-path', 'Enter');
  await until(() => page.evaluate(() => document.querySelectorAll('.df-dlg .df-row').length === 5), 2000);
  await page.evaluate(() => { const b = document.querySelector('.df-dlg .df-xfers-head .btn'); if (b) b.click(); }); // 清除已完成
  await rows.nth(1).click();
  await page.click('.df-dlg .dlg-foot .btn.primary');
  const slowRow = () => page.evaluate(() => {
    const row = Array.from(document.querySelectorAll('.df-dlg .df-x[data-dir="down"]')).find((r) => !r.dataset.kind);
    return row ? { cls: row.className, state: row.querySelector('.df-x-state').textContent, metrics: row.querySelector('.df-x-metrics').textContent,
      buttons: Array.from(row.querySelectorAll('.df-x-act button')).map((b) => b.title) } : null;
  });
  const moving = await until(async () => { const r = await slowRow(); return r && /[KM]B\/s/.test(r.metrics) && /已經過 0:0\d/.test(r.metrics) && /尚需 \d+:\d\d/.test(r.metrics) ? r : null; }, 6000);
  check('xferMetricsShown', !!moving && moving.buttons.join('|') === '暫停|中止' && /^下載中 \d+%$/.test(moving.state) && menu2 && menu2.some((x) => x.label === '檔案傳輸…'),
    { moving, now: await slowRow(), menu2 });
  await shot(page, 'devfiles-xfer-metrics-dark');
  await page.click('.df-dlg .df-x-act button[title="暫停"]');
  const pausedRow = await until(async () => { const r = await slowRow(); return r && /^已暫停 \d+%$/.test(r.state) ? r : null; }, 3000);
  const pausedAt = host.slowXfer.done;
  await sleep(1200);
  const stillPaused = await slowRow();
  check('xferPauseHolds', !!pausedRow && !!host.last('peerXferPause') && pausedRow.buttons.join('|') === '繼續|中止' && !/尚需|B\/s/.test(pausedRow.metrics)
    && /已經過/.test(pausedRow.metrics) && stillPaused.metrics === pausedRow.metrics && host.slowXfer.done === pausedAt, { pausedRow, stillPaused });
  await page.click('.df-dlg .df-x-act button[title="繼續"]');
  const resumed = await until(async () => { const r = await slowRow(); return r && /^下載中/.test(r.state) && host.slowXfer.done > pausedAt ? r : null; }, 3000);
  check('xferResume', !!resumed && !!host.last('peerXferResume') && host.last('peerXferResume').transferId === host.slowXfer.id, { resumed });

  // 關掉檔案對話框：傳輸在背景繼續，右下角顯示摘要；點了開「檔案傳輸」視窗，可以中止
  await page.keyboard.press('Escape');
  const dockText = () => page.evaluate(() => {
    const d = document.querySelector('.df-dock');
    return d && !d.hidden && !document.querySelector('.df-dlg') ? d.querySelector('.df-dock-text').textContent : null;
  });
  // 剛繼續的速度要累積 1 秒的進度才算得出來：等到摘要帶速度與尚需時間
  const dockShown = (await until(async () => { const t = await dockText(); return t && /B\/s/.test(t) ? t : null; }, 4000)) || (await dockText());
  check('xferDockInBackground', !!dockShown && /^傳輸中 1 個・[\d.]+ [KM]B\/s・尚需 \d+:\d\d$/.test(dockShown), dockShown);
  await shot(page, 'devfiles-xfer-dock-dark');
  await page.click('.df-dock-main');
  const panelRow = await until(() => page.evaluate(() => {
    const row = document.querySelector('.df-xfer-dlg .df-x');
    return row && !document.querySelector('.df-dock:not([hidden])') ? { name: row.querySelector('.df-x-name').textContent, buttons: Array.from(row.querySelectorAll('.df-x-act button')).map((b) => b.title) } : null;
  }), 3000);
  await shot(page, 'devfiles-xfer-panel-dark');
  await page.click('.df-xfer-dlg .df-x-act button[title="中止"]');
  const cancelled = await until(() => page.evaluate(() => {
    const row = document.querySelector('.df-xfer-dlg .df-x');
    return row && row.querySelector('.df-x-state').textContent === '已取消' ? { buttons: row.querySelector('.df-x-act').children.length } : null;
  }), 3000);
  check('xferPanelCancel', !!panelRow && panelRow.name.startsWith('LAB-WORKSTATION：') && panelRow.buttons.join('|') === '暫停|中止' && !!cancelled && cancelled.buttons === 0
    && !!host.last('peerXferCancel'),
    { panelRow, cancelled });
  await page.keyboard.press('Escape');
  const noDock = await until(() => page.evaluate(() => !document.querySelector('.df-xfer-dlg') && !document.querySelector('.df-dock:not([hidden])')), 2000);
  check('xferDockGoneWhenDone', !!noDock, noDock);
  host.slowXfer = null;

  // 遠端桌面（remotedesk.js）：選單開 → deskOpen（帶 commandId）→ 假宿主送一個真的 JPEG 影格與游標 → 畫在 canvas 上；
  // 滑鼠點、鍵盤按 A 換成輸入事件，確認併在輸入裡送；那台結束時收起畫面並提示
  await page.click((await cardSel('LAB-WORKSTATION')) + ' .mon-name', { button: 'right' });
  await until(menuItems, 1500);
  await page.click('.menu.df-menu .menu-item:nth-of-type(3)');
  const open = await until(() => host.last('deskOpen'), 2000);
  check('deskOpenSent', !!open && open.deviceId === m.LAB && /^[0-9A-Z]{26}$/.test(open.requestId || '') && /^[0-9A-Z]{26}$/.test(open.commandId || ''), open);
  // 那台接下了卻一直沒有畫面（鎖定中、螢幕關著、版本還不會說明）：不能一直停在「連線到…」；那台送來的說明照顯示、由那台清掉
  const statusText = () => page.evaluate(() => {
    const el = document.querySelector('.rd-status');
    return el && !el.hidden ? el.textContent : '';
  });
  const connecting = await statusText();
  const hint = await until(async () => { const t = await statusText(); return t && !t.startsWith('連線到') ? t : null; }, 12000);
  check('deskNoFrameHint', connecting === '連線到「LAB-WORKSTATION」…' && !!hint && hint.includes('LAB-WORKSTATION') && hint.includes('鎖定'), { connecting, hint });
  await shot(page, 'remotedesk-noframe-dark');
  const lockedText = '那台電腦目前鎖定中：鎖定畫面遠端看不到也操作不了。要有人在那台電腦前解除鎖定，解除之後這裡會自動恢復';
  host.send({ type: 'desk', sessionId: open.requestId, kind: 'status', seq: 0, body: { text: lockedText } });
  const locked = await until(async () => ((await statusText()) === lockedText ? true : null), 2000);
  await new Promise((r) => setTimeout(r, 1300));
  const stillLocked = await statusText();
  check('deskLockedStatus', !!locked && stillLocked === lockedText, { locked, stillLocked });
  await shot(page, 'remotedesk-locked-dark');
  host.send({ type: 'desk', sessionId: open.requestId, kind: 'status', seq: 0, body: { text: null } });
  const cleared = await until(async () => ((await statusText()) === '' ? true : null), 2000);
  check('deskStatusCleared', !!cleared, cleared);
  const jpeg = await page.evaluate(() => {
    const c = document.createElement('canvas');
    c.width = 64; c.height = 64;
    const x = c.getContext('2d');
    x.fillStyle = '#3b82f6'; x.fillRect(0, 0, 64, 64);
    x.fillStyle = '#fff'; x.fillRect(16, 16, 32, 32);
    return c.toDataURL('image/jpeg', 0.8).split(',')[1];
  });
  const png = await page.evaluate(() => {
    const c = document.createElement('canvas');
    c.width = 16; c.height = 16;
    const x = c.getContext('2d');
    x.fillStyle = '#fff'; x.beginPath(); x.moveTo(0, 0); x.lineTo(0, 14); x.lineTo(10, 10); x.fill();
    return c.toDataURL('image/png').split(',')[1];
  });
  // 第一張畫面的開機（視覺效果第十三批）：數 .rd-stage 加過幾次 .fx-crt——第一張畫面到的時候一次，之後的畫面不再加
  await page.evaluate(() => {
    window.__crt = 0;
    new MutationObserver((ms) => { for (const m of ms) for (const n of m.addedNodes) if (n.classList && n.classList.contains('fx-crt')) window.__crt++; }).observe(document.querySelector('.rd-stage'), { childList: true });
  });
  const tiles = [];
  for (let y = 0; y < 270; y += 64) for (let x = 0; x < 480; x += 64) tiles.push({ x, y, w: 64, h: 64, d: jpeg });
  host.send({ type: 'desk', sessionId: open.requestId, kind: 'frame', seq: 1, body: { w: 480, h: 270, key: true, part: 0, parts: 2, screen: 0, q: 'auto',
    screens: [{ i: 0, name: '螢幕 1', w: 3840, h: 2160, primary: true }, { i: 1, name: '螢幕 2', w: 1920, h: 1080, primary: false }], tiles: tiles.slice(0, 10) } });
  host.send({ type: 'desk', sessionId: open.requestId, kind: 'frame', seq: 1, body: { w: 480, h: 270, part: 1, parts: 2, screen: 0, q: 'auto', tiles: tiles.slice(10),
    cur: { x: 0.5, y: 0.5, v: true, img: png, hx: 0, hy: 0, sw: 3840 } } });
  const drawn = await until(() => page.evaluate(() => {
    const c = document.querySelector('.rd-canvas');
    if (!c || c.width !== 480) return null;
    const px = c.getContext('2d').getImageData(32, 32, 1, 1).data;
    const cur = document.querySelector('.rd-cursor');
    return { w: c.width, h: c.height, px: Array.from(px).slice(0, 3), screenBtn: !document.querySelector('.rd-tool[title="螢幕"]').hidden,
      cursor: !!cur && !cur.hidden, status: document.querySelector('.rd-status').hidden };
  }), 3000);
  check('deskFrameDrawn', !!drawn && drawn.h === 270 && drawn.px[0] > 200 && drawn.px[2] > 200 && drawn.screenBtn && drawn.cursor && drawn.status, drawn);
  const crt = await page.evaluate(() => {
    const el = document.querySelector('.rd-stage > .fx-crt');
    const of = (pseudo) => (el ? document.getAnimations().filter((a) => a.effect && a.effect.target === el && (a.effect.pseudoElement || null) === pseudo).map((a) => a.animationName) : null);
    return { added: window.__crt, self: of(null), shutters: [of('::before'), of('::after')], events: el ? getComputedStyle(el).pointerEvents : null };
  });
  const crtGone = await until(() => page.evaluate(() => (document.querySelector('.fx-crt') ? null : true)), 2500);
  const crtTotal = await page.evaluate(() => window.__crt);
  check('deskFirstFrameCrt', crt.added === 1 && !!crt.self && crt.self.includes('fx-crt') && crt.shutters.every((x) => x && x.includes('fx-crt-shut')) && crt.events === 'none'
    && !!crtGone && crtTotal === 1, { crt, crtGone, crtTotal });
  await shot(page, 'remotedesk-dark');
  // 有畫面但只能看（那台的鎖定畫面由鎖定畫面支援的服務擷取）：status 的 note 顯示在工具列、不蓋畫面；下一則沒帶 note 的 status 就收掉
  const noteText = '那台目前是鎖定畫面或系統管理員確認畫面：看得到，但還不能操作（開發中）';
  host.send({ type: 'desk', sessionId: open.requestId, kind: 'status', seq: 0, body: { text: null, note: noteText } });
  const noted = await until(() => page.evaluate(() => {
    const n = document.querySelector('.rd-note');
    const st = document.querySelector('.rd-status');
    return n && !n.hidden && n.textContent ? { text: n.textContent, statusHidden: st.hidden, inBar: !!n.closest('.rd-bar'), w: n.getBoundingClientRect().width } : null;
  }), 2000);
  await shot(page, 'remotedesk-viewonly');
  host.send({ type: 'desk', sessionId: open.requestId, kind: 'status', seq: 0, body: { text: null } });
  const noteGone = await until(() => page.evaluate(() => document.querySelector('.rd-note').hidden), 2000);
  check('deskViewOnlyNote', !!noted && noted.text === noteText && noted.statusHidden && noted.inBar && noted.w > 40 && !!noteGone, { noted, noteGone });
  // 點畫面正中間、按 A：確認併在輸入裡（每 66 ms 最多一包）
  const box = await page.locator('.rd-canvas').boundingBox();
  await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
  await page.keyboard.press('KeyA');
  const inputs = await until(() => {
    const list = host.received.filter((c) => c.cmd === 'desk' && c.kind === 'input');
    const events = list.flatMap((c) => (c.body.events || []));
    return events.some((e) => e.t === 'ku' && e.k === 0x41) ? { list, events } : null;
  }, 3000);
  const evs = inputs ? inputs.events : [];
  const down = evs.find((e) => e.t === 'md');
  check('deskInputSent', !!inputs && inputs.list.every((c) => c.sessionId === open.requestId) && inputs.list.some((c) => c.body.ack === 1)
    && !!down && down.b === 0 && Math.abs(down.x - 0.5) < 0.02 && Math.abs(down.y - 0.5) < 0.02 && evs.some((e) => e.t === 'kd' && e.k === 0x41),
    { inputs: inputs && inputs.list });
  // 放大縮小（2026-11-10）：工具列放大 4 次 → 倍數文字、transform、請那台傳清楚一點的畫面；放大時點正中間仍對到畫面中心；回到符合視窗
  const view = () => page.evaluate(() => {
    const c = document.querySelector('.rd-canvas');
    const m = /translate\(([-\d.]+)px,\s*([-\d.]+)px\) scale\(([\d.]+)\)/.exec(c.style.transform || '');
    return { label: document.querySelector('.rd-zoom').textContent, zoomed: document.querySelector('.rd-wrap').classList.contains('rd-zoomed'),
      left: m ? Number(m[1]) : null, top: m ? Number(m[2]) : null, zoom: m ? Number(m[3]) : null };
  });
  for (let i = 0; i < 4; i++) await page.click('.rd-tool[title="放大"]');
  const zoomedIn = await view();
  const sharper = await until(() => host.received.find((c) => c.cmd === 'desk' && c.kind === 'config' && c.body && c.body.maxWidth === 3840), 3000);
  await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
  const zoomClick = await until(() => {
    const evs = host.received.filter((c) => c.cmd === 'desk' && c.kind === 'input').flatMap((c) => c.body.events || []);
    const downs = evs.filter((e) => e.t === 'md');
    return downs.length >= 2 ? downs[downs.length - 1] : null;
  }, 3000);
  check('deskZoomToolbar', zoomedIn.label === '244%' && zoomedIn.zoomed && Math.abs(zoomedIn.zoom - 2.4414) < 0.01 && !!sharper
    && !!zoomClick && Math.abs(zoomClick.x - 0.5) < 0.02 && Math.abs(zoomClick.y - 0.5) < 0.02, { zoomedIn, sharper: !!sharper, zoomClick });
  await shot(page, 'remotedesk-zoomed-dark');
  await page.click('.rd-zoom');
  const reset = await view();
  const back = await until(() => host.received.filter((c) => c.cmd === 'desk' && c.kind === 'config' && c.body && c.body.maxWidth === 1920).length ? true : null, 3000);
  // Ctrl＋滾輪：以滑鼠的位置放大（不送給那台）
  const wheelsBefore = host.received.filter((c) => c.cmd === 'desk' && c.kind === 'input').flatMap((c) => c.body.events || []).filter((e) => e.t === 'wh').length;
  await page.mouse.move(box.x + box.width * 0.25, box.y + box.height * 0.25);
  await page.keyboard.down('Control');
  for (let i = 0; i < 3; i++) await page.mouse.wheel(0, -200);
  await page.keyboard.up('Control');
  await sleep(300);
  const wheeled = await view();
  const wheelsAfter = host.received.filter((c) => c.cmd === 'desk' && c.kind === 'input').flatMap((c) => c.body.events || []).filter((e) => e.t === 'wh').length;
  check('deskZoomResetAndCtrlWheel', reset.label === '符合視窗' && !reset.zoomed && reset.zoom === 1 && !!back && wheeled.zoom > 1.5 && wheelsAfter === wheelsBefore,
    { reset, back: !!back, wheeled, wheelsBefore, wheelsAfter });
  await page.click('.rd-zoom');

  // 手機的兩指捏合（CDP 的觸控事件）：放大；放大後兩指一起移＝平移，不送捲動給那台
  const cdp = await page.context().newCDPSession(page);
  await cdp.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 5 });
  const cx = box.x + box.width / 2;
  const cy = box.y + box.height / 2;
  const touch = (type, pts) => cdp.send('Input.dispatchTouchEvent', { type, touchPoints: pts.map((p, i) => ({ x: p[0], y: p[1], id: i + 1 })) });
  await touch('touchStart', [[cx - 40, cy], [cx + 40, cy]]);
  for (let d = 50; d <= 200; d += 15) await touch('touchMove', [[cx - d, cy], [cx + d, cy]]);
  await touch('touchEnd', []);
  await sleep(200);
  const pinched = await view();
  await touch('touchStart', [[cx - 60, cy], [cx + 60, cy]]);
  for (let dx = 10; dx <= 120; dx += 10) await touch('touchMove', [[cx - 60 + dx, cy], [cx + 60 + dx, cy]]);
  await touch('touchEnd', []);
  await sleep(200);
  const panned = await view();
  const wheelsTouch = host.received.filter((c) => c.cmd === 'desk' && c.kind === 'input').flatMap((c) => c.body.events || []).filter((e) => e.t === 'wh').length;
  check('deskPinchZoomAndPan', pinched.zoom > 2 && panned.zoom === pinched.zoom && panned.left > pinched.left && wheelsTouch === wheelsAfter,
    { pinched, panned, wheelsTouch, wheelsAfter });
  await cdp.send('Emulation.setTouchEmulationEnabled', { enabled: false });
  await cdp.detach();

  // 那台結束：收起畫面、提示說明
  host.send({ type: 'desk', sessionId: open.requestId, kind: 'end', seq: 0, body: { reason: 'targetClosed', text: '那台的人中斷了遠端桌面' } });
  const ended = await until(() => page.evaluate(() => (!document.querySelector('.rd-wrap')
    ? Array.from(document.querySelectorAll('.toast')).map((t) => t.textContent).join('|') : null)), 2000);
  check('deskEnded', ended !== null && ended.includes('那台的人中斷了遠端桌面'), ended);

  // 輸入的端對端加密（deskseal.js）：再開一次。假宿主扮演被看的那台——以 deskOpen 的 viewerKey 算金鑰、第一個封包回自己的公鑰（kx），
  // 之後網頁送的事件要是密文（封包裡沒有明文的 events），以同一把金鑰解得開、內容就是按的鍵；工具列標出「輸入已加密」
  await page.click((await cardSel('LAB-WORKSTATION')) + ' .mon-name', { button: 'right' });
  await until(menuItems, 1500);
  await page.click('.menu.df-menu .menu-item:nth-of-type(3)');
  const open2 = await until(() => { const o = host.last('deskOpen'); return o && o.requestId !== open.requestId ? o : null; }, 3000);
  const target = open2 && typeof open2.viewerKey === 'string' ? await sealTarget(open2.requestId, open2.viewerKey) : null;
  let sealedChecks = { open: !!open2, viewerKey: open2 && open2.viewerKey };
  let secureChecks = {};
  if (target) {
    host.send({ type: 'desk', sessionId: open2.requestId, kind: 'status', seq: 0, body: { text: null, kx: { v: 1, pub: target.publicKey } } });
    host.send({ type: 'desk', sessionId: open2.requestId, kind: 'frame', seq: 1, body: { w: 480, h: 270, key: true, screen: 0, q: 'auto',
      screens: [{ i: 0, name: '螢幕 1', w: 3840, h: 2160, primary: true }], tiles } });
    const badge = await until(() => page.evaluate(() => {
      const el = document.querySelector('.rd-seal');
      return el && !el.hidden ? { text: el.textContent, waiting: !document.querySelector('.rd-status').hidden } : null;
    }), 3000);
    await until(() => page.evaluate(() => { const c = document.querySelector('.rd-canvas'); return c && c.width === 480; }), 3000);
    const box2 = await page.locator('.rd-canvas').boundingBox();
    await page.mouse.click(box2.x + box2.width / 2, box2.y + box2.height / 2);
    await page.keyboard.press('KeyB');
    const mine = () => host.received.filter((c) => c.cmd === 'desk' && c.kind === 'input' && c.sessionId === open2.requestId);
    await until(() => mine().filter((c) => c.body.e2e).length >= 1, 3000);
    await sleep(400);
    const packets = mine();
    const opened = [];
    let failed = 0;
    for (const c of packets.filter((x) => x.body.e2e)) {
      try { opened.push(...(await target.open(c.body.e2e.n, c.body.e2e.ct)).events); } catch { failed++; }
    }
    const numbers = packets.filter((x) => x.body.e2e).map((x) => x.body.e2e.n);
    sealedChecks = {
      badge, packets: packets.length, plainEvents: packets.filter((c) => c.body.events).length, failed, numbers,
      opened, json: JSON.stringify(packets).includes('"k":66'),
    };

    // 安全桌面的輸入（鎖定畫面支援）：那台說現在是安全桌面（status 的 secure）。沒有服務的公鑰＝只能看，事件不送；
    // 有（svc）＝事件改以服務的金鑰加密、多帶 k: 'svc'（那台的 app 解不開，只有服務解得開）；離開安全桌面後回到給 app 的那一把、編號接著算
    const eventPackets = () => mine().filter((c) => c.body.events || c.body.e2e);
    const before = eventPackets().length;
    host.send({ type: 'desk', sessionId: open2.requestId, kind: 'status', seq: 0, body: { text: null, secure: true, note: '只能看' } });
    await until(() => page.evaluate(() => { const el = document.querySelector('.rd-note'); return !!el && !el.hidden; }), 2000);
    await page.keyboard.press('KeyC');
    await sleep(500);
    const dropped = eventPackets().length - before;

    const service = await sealTarget(open2.requestId, open2.viewerKey, 'myriagent-desk-secure-input-v1');
    host.send({ type: 'desk', sessionId: open2.requestId, kind: 'status', seq: 0, body: { text: null, secure: true, svc: { v: 1, pub: service.publicKey } } });
    await until(() => page.evaluate(() => { const el = document.querySelector('.rd-note'); return !!el && el.hidden; }), 2000);
    await sleep(150);
    await page.keyboard.press('KeyD');
    await until(() => eventPackets().slice(before).some((c) => c.body.e2e && c.body.e2e.k === 'svc'), 3000);
    await sleep(300);
    const forService = eventPackets().slice(before);
    const serviceOpened = [];
    let appCouldOpen = 0;
    for (const c of forService.filter((x) => x.body.e2e)) {
      try { serviceOpened.push(...(await service.open(c.body.e2e.n, c.body.e2e.ct)).events); } catch { /* 解不開：下面的檢查會看到 */ }
      try { await target.open(c.body.e2e.n, c.body.e2e.ct); appCouldOpen++; } catch { /* 應該解不開 */ }
    }
    // 服務的公鑰從 status 消失又出現（那台螢幕關了又回到鎖定畫面）：同一把金鑰，編號接著算、不從 1 重來
    const lastServiceN = Math.max(...forService.filter((c) => c.body.e2e).map((c) => c.body.e2e.n));
    host.send({ type: 'desk', sessionId: open2.requestId, kind: 'status', seq: 0, body: { text: '那台的螢幕關著' } });
    await sleep(150);
    host.send({ type: 'desk', sessionId: open2.requestId, kind: 'status', seq: 0, body: { text: null, secure: true, svc: { v: 1, pub: service.publicKey } } });
    await sleep(250);
    const beforeAgain = eventPackets().length;
    await page.keyboard.press('KeyF');
    await until(() => eventPackets().length > beforeAgain, 3000);
    await sleep(300);
    const againPackets = eventPackets().slice(beforeAgain).filter((c) => c.body.e2e);
    const againOpened = [];
    for (const c of againPackets) {
      try { againOpened.push(...(await service.open(c.body.e2e.n, c.body.e2e.ct)).events); } catch { /* 下面的檢查會看到 */ }
    }
    const afterSecure = eventPackets().length;
    host.send({ type: 'desk', sessionId: open2.requestId, kind: 'status', seq: 0, body: { text: null } });
    await sleep(200);
    await page.keyboard.press('KeyE');
    await until(() => eventPackets().length > afterSecure, 3000);
    await sleep(300);
    const back = eventPackets().slice(afterSecure);
    const backOpened = [];
    for (const c of back.filter((x) => x.body.e2e)) {
      try { backOpened.push(...(await target.open(c.body.e2e.n, c.body.e2e.ct)).events); } catch { /* 下面的檢查會看到 */ }
    }
    secureChecks = {
      dropped,
      forService: forService.map((c) => (c.body.e2e ? { n: c.body.e2e.n, k: c.body.e2e.k || null } : 'plain')),
      serviceOpened, appCouldOpen,
      back: back.map((c) => (c.body.e2e ? { n: c.body.e2e.n, k: c.body.e2e.k || null } : 'plain')), backOpened,
      lastAppN: numbers[numbers.length - 1],
      lastServiceN, again: againPackets.map((c) => ({ n: c.body.e2e.n, k: c.body.e2e.k || null })), againOpened,
    };
    host.send({ type: 'desk', sessionId: open2.requestId, kind: 'end', seq: 0, body: { reason: 'targetClosed', text: '那台的人中斷了遠端桌面' } });
    await until(() => page.evaluate(() => !document.querySelector('.rd-wrap')), 2000);
  }
  check('deskInputSealed', !!target && !!sealedChecks.badge && sealedChecks.badge.text.includes('輸入已加密')
    && sealedChecks.plainEvents === 0 && sealedChecks.failed === 0 && !sealedChecks.json
    && sealedChecks.numbers.length > 0 && sealedChecks.numbers.every((n, i) => n === i + 1)
    && sealedChecks.opened.some((e) => e.t === 'md' && e.b === 0) && sealedChecks.opened.some((e) => e.t === 'kd' && e.k === 0x42)
    && sealedChecks.opened.some((e) => e.t === 'ku' && e.k === 0x42), sealedChecks);
  check('deskSecureInput', !!target && secureChecks.dropped === 0
    && secureChecks.forService.length > 0 && secureChecks.forService.every((p, i) => p !== 'plain' && p.k === 'svc' && p.n === i + 1)
    && secureChecks.serviceOpened.some((e) => e.t === 'kd' && e.k === 0x44) && secureChecks.serviceOpened.every((e) => e.k !== 0x43)
    && secureChecks.appCouldOpen === 0
    && secureChecks.again.length > 0 && secureChecks.again.every((p, i) => p.k === 'svc' && p.n === secureChecks.lastServiceN + i + 1)
    && secureChecks.againOpened.some((e) => e.t === 'kd' && e.k === 0x46)
    && secureChecks.back.length > 0 && secureChecks.back.every((p, i) => p !== 'plain' && p.k === null && p.n === secureChecks.lastAppN + i + 1)
    && secureChecks.backOpened.some((e) => e.t === 'kd' && e.k === 0x45), secureChecks);

  // 伺服器那台的遠端桌面（2026-12-03）：hub 帶 desk 之後，伺服器卡片的右鍵選單只有「遠端桌面…」，開的 deskOpen 的 deviceId 是保留給伺服器的 id
  host.hubDesk = true;
  const hubDeskMenu = await until(async () => {
    await page.keyboard.press('Escape');
    await page.click('#monitor .mon-dev[data-kind="hub"] .mon-name', { button: 'right' });
    const list = await until(menuItems, 400);
    return list && list.length ? list : null;
  }, 5000, 300);
  await shot(page, 'devfiles-hub-menu-dark');
  const deskCountBefore = host.received.filter((c) => c.cmd === 'deskOpen').length;
  if (hubDeskMenu) await page.click('.menu.df-menu .menu-item:has-text("遠端桌面")');
  const hubOpen = await until(() => { const list = host.received.filter((c) => c.cmd === 'deskOpen'); return list.length > deskCountBefore ? list[list.length - 1] : null; }, 2000);
  const hubTitle = await until(() => page.evaluate(() => { const el = document.querySelector('.rd-wrap'); return el ? el.textContent : null; }), 2000);
  check('devfilesHubDesk', !!hubDeskMenu && hubDeskMenu.map((x) => x.label).join('|') === '遠端桌面…' && hubDeskMenu.every((x) => !x.disabled)
    && !!hubOpen && hubOpen.deviceId === 'd_00000000000000000000000000' && /^[0-9A-Z]{26}$/.test(hubOpen.commandId || '')
    && !!hubTitle && hubTitle.includes('Hub 主機（HUB-PC）'), { hubDeskMenu, hubOpen, hubTitle: hubTitle && hubTitle.slice(0, 80) });
  if (hubOpen) host.send({ type: 'desk', sessionId: hubOpen.requestId, kind: 'end', seq: 0, body: { reason: 'targetClosed', text: '伺服器那台中斷了遠端桌面' } });
  await until(() => page.evaluate(() => !document.querySelector('.rd-wrap')), 2000);
  clearInterval(host.statsTimer);
  await closeApp(app);

  // 回復上一個排版（2026-12-07）：init 帶 layoutBackup 時這台的卡片可以按，說明回到哪個時候；確認後送 layoutRestore
  const backupApp = await openApp('devfiles-layout-backup', { vp, layout: m.LAYOUT, remote, layoutBackup: { at: NOW - 3600_000, source: 'LAB-WORKSTATION' }, hostSetup: m.pumpSetup({ paired: true }) });
  try {
    const bp = backupApp.page;
    await until(() => bp.evaluate(() => !!document.querySelector('#monitor .mon-dev[data-self="true"] .mon-name')), 5000);
    await bp.click('#monitor .mon-dev[data-self="true"] .mon-name', { button: 'right' });
    const restoreItem = await until(() => bp.evaluate(() => {
      const b = Array.from(document.querySelectorAll('.menu.df-menu .menu-item')).find((x) => x.querySelector('.mi-label').textContent === '回復上一個排版');
      return b ? { disabled: b.disabled, desc: (b.querySelector('.mi-desc') || {}).textContent || b.title || '' } : null;
    }), 2000);
    await bp.click('.menu.df-menu .menu-item:has-text("回復上一個排版")');
    const restoreDlg = await until(() => bp.evaluate(() => { const d = document.querySelector('.dlg-confirm'); return d ? d.querySelector('.confirm-msg').textContent : null; }), 2000);
    if (restoreDlg) await bp.click('.dlg-confirm .btn.primary');
    const restoreCmd = await until(() => backupApp.host.last('layoutRestore'), 2000);
    check('devfilesLayoutRestore', !!restoreItem && !restoreItem.disabled && restoreItem.desc.includes('套用「LAB-WORKSTATION」之前的排版')
      && !!restoreDlg && restoreDlg.includes('套用「LAB-WORKSTATION」之前的排版') && !!restoreCmd, { restoreItem, restoreDlg, restoreCmd });
  } finally {
    clearInterval(backupApp.host.statsTimer);
    await closeApp(backupApp);
  }
}


/**
 * 輸入的端對端加密裡被看的那台（探針扮演；演算法同宿主的 DeskSealRules 與網頁的 deskseal.js）：以自己新產生的金鑰與看的一方的公鑰算出金鑰，
 * 回自己的公鑰與解開一包的函式（解不開會丟例外）
 */
async function sealTarget(sessionId, viewerPublic, label = 'myriagent-desk-input-v1') {
  const subtle = webcrypto.subtle;
  const ecdh = { name: 'ECDH', namedCurve: 'P-256' };
  const fromB64 = (t) => new Uint8Array(Buffer.from(t.replace(/-/g, '+').replace(/_/g, '/'), 'base64'));
  const toB64 = (b) => Buffer.from(b).toString('base64').replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
  const enc = new TextEncoder();
  const pair = await subtle.generateKey(ecdh, false, ['deriveBits']);
  const targetRaw = new Uint8Array(await subtle.exportKey('raw', pair.publicKey));
  const viewerRaw = fromB64(viewerPublic);
  const peer = await subtle.importKey('raw', viewerRaw, ecdh, false, []);
  const shared = await subtle.deriveBits({ name: 'ECDH', public: peer }, pair.privateKey, 256);
  const material = await subtle.importKey('raw', shared, 'HKDF', false, ['deriveKey']);
  const prefix = enc.encode(label);
  const info = new Uint8Array(prefix.length + 1 + 130);
  info.set(prefix, 0); info.set(viewerRaw, prefix.length + 1); info.set(targetRaw, prefix.length + 66);
  const key = await subtle.deriveKey({ name: 'HKDF', hash: 'SHA-256', salt: enc.encode(sessionId), info }, material, { name: 'AES-GCM', length: 256 }, false, ['decrypt']);
  return {
    publicKey: toB64(targetRaw),
    async open(n, ct) {
      const iv = new Uint8Array(12);
      new DataView(iv.buffer).setBigUint64(4, BigInt(n));
      const plain = await subtle.decrypt({ name: 'AES-GCM', iv, additionalData: enc.encode(label + '|' + sessionId + '|' + n), tagLength: 128 }, key, fromB64(ct));
      return JSON.parse(new TextDecoder().decode(plain));
    },
  };
}
