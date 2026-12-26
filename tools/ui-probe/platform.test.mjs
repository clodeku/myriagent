// 兩個平台的用語、按鍵與路徑寫法（Web/platform.js 與用到它的規則）。執行：node --test platform.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import { isMac, FILE_MANAGER, keyLabel, accel, isPosixPath, separatorOf, joinPath } from '../../src/Myriagent/Web/platform.js';
import { normalizePath, crumbs, isDriveRoot, pickTarget } from '../../src/Myriagent/Web/devicefilesrules.js';
import { formatExternalFolder } from '../../src/Myriagent/Web/importrules.js';
import { fileLink } from '../../src/Myriagent/Web/filelinkrules.js';

test('不是 Mac 的原生外殼（含瀏覽器版）照一般的寫法', () => {
  assert.equal(isMac, false);
  assert.equal(FILE_MANAGER, '檔案總管');
  assert.equal(keyLabel('隱藏側欄（Ctrl+B）'), '隱藏側欄（Ctrl+B）');
});

test('Mac 的快捷鍵寫成 ⌘，⇧ 在前面', () => {
  assert.equal(keyLabel('（Ctrl+Shift+M）', true), '（⇧⌘M）');
  assert.equal(keyLabel('分割窗格（Ctrl+\\）', true), '分割窗格（⌘\\）');
  assert.equal(keyLabel('Ctrl+Enter', true), '⌘Enter');
});

test('主要修飾鍵：Mac 只認 ⌘，其他只認 Ctrl', () => {
  assert.equal(accel({ metaKey: true }, true), true);
  assert.equal(accel({ ctrlKey: true }, true), false);
  assert.equal(accel({ ctrlKey: true }, false), true);
  assert.equal(accel({ metaKey: true }, false), false);
  assert.equal(accel({ ctrlKey: true, altKey: true }, false), false);   // AltGr
});

test('路徑看它自己的寫法，不看這台是什麼系統', () => {
  assert.equal(isPosixPath('/Users/me'), true);
  assert.equal(isPosixPath('//server/share'), false);
  assert.equal(isPosixPath('C:\\repo'), false);
  assert.equal(separatorOf('/Users/me'), '/');
  assert.equal(joinPath('/Users/me/', 'a\\b.txt'), '/Users/me/a/b.txt');
  assert.equal(joinPath('D:\\資料', 'a\\b.txt'), 'D:\\資料\\a\\b.txt');
});

test('檔案傳輸的路徑列認得 Mac 的路徑', () => {
  assert.equal(normalizePath(' "/Users//me/專案/" '), '/Users/me/專案');
  assert.equal(normalizePath('/'), '/');
  assert.equal(normalizePath('d:/資料/'), 'D:\\資料');
  assert.deepEqual(crumbs('/Users/me'), [{ label: '磁碟', path: '/' }, { label: 'Users', path: '/Users' }, { label: 'me', path: '/Users/me' }]);
  assert.equal(isDriveRoot('/'), true);
  assert.equal(isDriveRoot('/Volumes/Backup'), true);
  assert.equal(isDriveRoot('/Users'), false);
  assert.deepEqual(pickTarget({ path: '/Users/me', typed: '/Users/me/' }), { enabled: true, path: '/Users/me', check: false, text: '/Users/me' });
});

test('匯入清單的資料夾名稱照原本的寫法', () => {
  assert.equal(formatExternalFolder('/Users/me/repo/demo'), 'repo/demo');
  assert.equal(formatExternalFolder('/tmp'), '/tmp');
});

test('檔案連結收兩種寫法，不收網路路徑', () => {
  assert.deepEqual(fileLink('#local-file=' + encodeURIComponent('/Users/me/報告.pdf')), { path: '/Users/me/報告.pdf', remote: true });
  assert.deepEqual(fileLink('https://myriagent.local/open?path=' + encodeURIComponent('C:\\a.txt')), { path: 'C:\\a.txt', remote: false });
  assert.equal(fileLink('#local-file=' + encodeURIComponent('//server/a.txt')), null);
  assert.equal(fileLink('#local-file=' + encodeURIComponent('\\\\server\\a.txt')), null);
});
