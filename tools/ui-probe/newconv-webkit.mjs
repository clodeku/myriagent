// 手機按「＋新對話」在 WebKit（和 iPhone 同一個引擎）上跑一次：live-newconv.mjs 的全部情境。
// 用法：cd tools/ui-probe && node newconv-webkit.mjs（要裝過 Playwright 的 WebKit：npx playwright install webkit）；截圖在 out-webkit-newconv/
import { webkit } from 'playwright';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import * as HP from './hub-page.mjs';
import { runNewConversation } from './live-newconv.mjs';

const OUT = path.join(path.dirname(fileURLToPath(import.meta.url)), 'out-webkit-newconv');
fs.rmSync(OUT, { recursive: true, force: true });
fs.mkdirSync(OUT, { recursive: true });
const NOW = Date.now();
let failed = 0;
const check = (name, ok, detail) => { if (!ok) failed++; console.log(`[${ok ? '通過' : '失敗'}] ${name} ${ok ? '' : JSON.stringify(detail).slice(0, 1500)}`); };
const shot = async (app, name) => { await HP.sleep(200); await app.page.screenshot({ path: path.join(OUT, name + '.png') }); };
const userAgent = 'Mozilla/5.0 (iPhone; CPU iPhone OS 27_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/27.2 Mobile/15E148 Safari/604.1';

const browser = await webkit.launch();
console.log('WebKit', browser.version());
try {
  await runNewConversation({ H: HP.createPages(browser, { now: NOW }), HP, NOW, check, shot, sleep: HP.sleep, until: HP.until, userAgent, tag: 'WebKit' });
} catch (e) {
  failed++;
  console.log('探針出錯', e.stack || e);
} finally {
  await Promise.race([browser.close(), HP.sleep(3000)]);
}
process.exit(failed ? 1 : 0);
