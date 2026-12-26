// 操作以探針模式執行的 Mac 版（MYRIAGENT_AGENT_PROBE=資料夾；src/*.Mac/Shell/ProbeRunner.Mac.cs）。在 Mac 上執行（要 node）：
//   node drive.mjs <探針資料夾> wait [秒]            等 app 準備好
//   node drive.mjs <探針資料夾> eval [第幾個視窗] <  腳本.js     在網頁裡執行（函式本體，可以 await、return），印出結果
//   node drive.mjs <探針資料夾> shot <名稱> [第幾個視窗]         網頁畫面 → out/<名稱>.png
//   node drive.mjs <探針資料夾> quit                 照一般流程結束
import fs from 'node:fs';
import path from 'node:path';

const [folder, action, ...rest] = process.argv.slice(2);
const sleep = ms => new Promise(r => setTimeout(r, ms));

async function until(file, ms) {
  for (const end = Date.now() + ms; Date.now() < end; await sleep(50))
    if (fs.existsSync(file)) return JSON.parse(fs.readFileSync(file, 'utf8'));
  throw new Error(`等不到 ${path.basename(file)}（${ms / 1000} 秒）`);
}

async function send(name, extension, text) {
  const result = path.join(folder, 'out', name + '.json');
  fs.rmSync(result, { force: true });
  const file = path.join(folder, 'in', name + extension);
  fs.writeFileSync(file + '.tmp', text);
  fs.chmodSync(file + '.tmp', 0o666);
  fs.renameSync(file + '.tmp', file);
  return until(result, 60000);
}

const prefix = n => n > 1 ? `w${n}-` : '';
let reply;
if (action === 'wait') reply = await until(path.join(folder, 'ready.json'), Number(rest[0] ?? 40) * 1000);
else if (action === 'eval') reply = await send(prefix(Number(rest[0] ?? 1)) + 'e' + Date.now(), '.js', fs.readFileSync(0, 'utf8'));
else if (action === 'shot') reply = await send(prefix(Number(rest[1] ?? 1)) + rest[0], '.shot', '');
else if (action === 'quit') reply = await send('quit', '.quit', '');
else throw new Error('用法見檔頭');
console.log(typeof reply.value === 'string' ? reply.value : JSON.stringify(reply.value ?? reply, null, 1));
if (reply.error) process.exitCode = 1;
