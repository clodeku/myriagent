#!/usr/bin/env node
// Mac 版自動換版的端到端（Windows 的在 tools/update-e2e）：以這次產生的測試金鑰建三個版本，在 Mac 上依序跑——
// 安裝 → 竄改的套件、別把金鑰（都不換）→ 換到新版 → 降版（不換）→ 新版一啟動就當掉（退回）→ 直接開較新的一份（舊的交棒）。
//
//   node tools/mac/update-e2e.mjs [--work <資料夾>] [--reuse] [--ssh mac] [--keep] [--applications]
//     --work           建置的輸出（預設 %TEMP%\myriagent-tools\mac-update-e2e）；--reuse 沿用上次建好的三個版本
//     --applications   安裝位置放在「應用程式」底下的測試資料夾：驗那裡的互換不會被系統的 App 管理權限擋下
//
// 在開發機（Windows）執行；場景以 ssh 在 Mac 上跑，app 以主控台登入的使用者執行，資料、安裝位置都在暫存資料夾，結束時刪掉。
// 執行期間那台的畫面上會出現 app 的視窗（真的 WebKit 與健康閘門），不要操作它。約 1 分鐘；第一次另外要建置三次，約 3 分鐘。
import { spawnSync, spawn, execFileSync } from 'node:child_process';
import { createHash, generateKeyPairSync, sign, createPrivateKey, createPublicKey } from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const RELEASES = [1, 2, 3].map(n => ({ version: `0.2.900${n}`, release: `0.2.900${n}-e2e000${n}`, build: `e2e000${n}`, commit: `e2e000${n}`.padEnd(40, '0') }));
const TAMPERED = '0.2.9008-e2e0008', WRONG_KEY = '0.2.9009-e2e0009';
const PLATFORM = 'osx-arm64';
const args = process.argv.slice(2);
const option = name => { const i = args.indexOf(name); return i < 0 ? null : args[i + 1]; };

if (args[0] === '--scenario')
  process.exit(await scenario(args[1], args.includes('--applications')));
else
  process.exit(build());

// ───── 開發機：建置、打包、簽章、送過去 ─────

function build() {
  const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
  const work = path.resolve(option('--work') ?? path.join(os.tmpdir(), 'myriagent-tools', 'mac-update-e2e'));
  const host = option('--ssh') ?? 'mac';
  const remote = `/private/tmp/myriagent-update-e2e-${process.pid}`;
  const run = (file, list, opts = {}) => {
    const r = spawnSync(file, list, { encoding: 'utf8', maxBuffer: 1 << 26, windowsHide: true, ...opts });
    if (r.status !== 0)
      throw new Error(`${path.basename(file)} ${list.slice(0, 4).join(' ')} 結束碼 ${r.status}\n${(r.stdout ?? '').slice(-3000)}${(r.stderr ?? '').slice(-2000)}`);
    return r.stdout;
  };

  const keyFile = path.join(work, 'test-key.pem');
  if (!args.includes('--reuse') || !fs.existsSync(keyFile)) {
    fs.rmSync(work, { recursive: true, force: true });
    fs.mkdirSync(path.join(work, 'source'), { recursive: true });
    // 只給這次的測試建置用的金鑰（app 只在 MYRIAGENT_UPDATE_E2E=1 時認它），不是發佈金鑰
    fs.writeFileSync(keyFile, generateKeyPairSync('ec', { namedCurve: 'P-256' }).privateKey.export({ type: 'pkcs8', format: 'pem' }));
    const spki = spkiOf(createPrivateKey(fs.readFileSync(keyFile)));
    const tool = path.join(repo, 'tools', 'release-tool');
    run('dotnet', ['build', tool, '-c', 'Release', '-nodeReuse:false', '-v', 'quiet']);
    for (const r of RELEASES) {
      const started = Date.now();
      const out = path.join(work, r.release);
      run('powershell', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(repo, 'tools', 'mac', 'Build-MacApp.ps1'), '-Out', out,
        '-Version', r.version, '-Release', r.release, '-Commit', r.commit, '-TestKeySpki', spki, '-SshHost', host]);
      run('dotnet', ['run', '--project', tool, '-c', 'Release', '--no-build', '--', 'package', '--publish-dir', path.join(out, 'app'),
        '--release', r.release, '--commit', r.commit, '--out', path.join(work, 'packages'), '--platform', PLATFORM]);
      fs.rmSync(path.join(out, 'publish'), { recursive: true, force: true });
      console.log(`建好 ${r.release}（${((Date.now() - started) / 1000).toFixed(0)} 秒）`);
    }
  }

  // 每個情境的來源資料夾：latest.json＋清單＋簽章＋套件
  const key = createPrivateKey(fs.readFileSync(keyFile));
  const source = path.join(work, 'source');
  fs.rmSync(source, { recursive: true, force: true });
  fs.mkdirSync(source, { recursive: true });
  const names = release => ({ zip: `myriagent-${release}-${PLATFORM}.zip`, manifest: `myriagent-${release}-${PLATFORM}.manifest.json`, sig: `myriagent-${release}-${PLATFORM}.manifest.sig` });
  const add = (release, manifest, signer) => {
    fs.writeFileSync(path.join(source, names(release).manifest), manifest);
    fs.writeFileSync(path.join(source, names(release).sig), signManifest(manifest, signer));
  };
  for (const r of RELEASES)
    add(r.release, fs.readFileSync(path.join(work, 'packages', names(r.release).manifest)), key);
  // 假的兩版：清單是 v2 的改名（格式、檔案清單照舊），套件由 Mac 那邊以 v2 的複製、改一個位元組
  const v2 = RELEASES[1];
  const renamed = release => Buffer.from(fs.readFileSync(path.join(work, 'packages', names(v2.release).manifest), 'utf8')
    .replaceAll(v2.version, release.split('-')[0]).replaceAll(v2.commit, release.split('-')[1].padEnd(40, '0')).replaceAll(v2.build, release.split('-')[1]));
  add(TAMPERED, renamed(TAMPERED), key);
  add(WRONG_KEY, renamed(WRONG_KEY), generateKeyPairSync('ec', { namedCurve: 'P-256' }).privateKey);

  run('ssh', ['-o', 'BatchMode=yes', host, `mkdir -p ${remote}/dmg`]);
  try {
    const files = [...fs.readdirSync(source).map(n => path.join('source', n)), ...RELEASES.map(r => path.join('packages', names(r.release).zip))];
    fs.copyFileSync(fileURLToPath(import.meta.url), path.join(work, 'update-e2e.mjs'));
    run('scp', ['-q', '-o', 'BatchMode=yes', ...files, 'update-e2e.mjs', `${host}:${remote}/`], { cwd: work });
    const r = spawnSync('ssh', ['-o', 'BatchMode=yes', host, `PATH=/opt/homebrew/bin:/usr/local/bin:$PATH node ${remote}/update-e2e.mjs --scenario ${remote}${args.includes('--applications') ? ' --applications' : ''}`],
      { stdio: 'inherit', windowsHide: true });
    return r.status ?? 1;
  } finally {
    if (args.includes('--keep')) console.log(`留著：${host}:${remote}`);
    else run('ssh', ['-o', 'BatchMode=yes', host, `rm -rf ${remote}`]);
  }
}

function spkiOf(key) {
  return createPublicKey(key).export({ type: 'spki', format: 'der' }).toString('base64url');
}

function signManifest(manifest, key) {
  const payload = Buffer.from(`myriagent-desktop-release-v1\n${createHash('sha256').update(manifest).digest('hex')}`);
  const kid = createHash('sha256').update(createPublicKey(key).export({ type: 'spki', format: 'der' })).digest('hex').slice(0, 16);
  return JSON.stringify({ kid, sig: sign('sha256', payload, { key, dsaEncoding: 'ieee-p1363' }).toString('base64url') });
}

// ───── Mac：依序跑各個情境（root 執行，app 以主控台的使用者執行） ─────

async function scenario(dir, inApplications) {
  const user = execFileSync('/usr/bin/stat', ['-f', '%Su %u', '/dev/console'], { encoding: 'utf8' }).trim().split(' ');
  if (user[0] === 'root') { console.log('沒有人登入桌面：app 開不了視窗'); return 2; }
  const home = execFileSync('/usr/bin/dscl', ['.', '-read', `/Users/${user[0]}`, 'NFSHomeDirectory'], { encoding: 'utf8' }).split(':')[1].trim();
  const [v1, v2, v3] = RELEASES;
  const root = inApplications ? `/Applications/myriagent-update-e2e-${process.pid}` : path.join(dir, 'root');
  const data = path.join(dir, 'data'), source = path.join(dir, 'offer'), unpacked = path.join(dir, 'unpacked');
  const app = path.join(root, 'Clode Myriagent.app');
  const exeIn = bundle => path.join(bundle, 'Contents', 'MacOS', 'Myriagent');
  const zipOf = release => `myriagent-${release}-${PLATFORM}.zip`;
  let failed = false;
  const step = (name, ok, note = '') => { failed ||= !ok; console.log(`${ok ? '✓' : '✗'} ${name}${note ? `：${note}` : ''}`); return ok; };
  const sleep = ms => new Promise(r => setTimeout(r, ms));
  const until = async (test, ms) => { for (const end = Date.now() + ms; ;) { try { if (test()) return true; } catch { /* 正在換檔：再看一次 */ } if (Date.now() > end) return false; await sleep(200); } };
  const read = file => { try { return fs.readFileSync(file, 'utf8'); } catch { return ''; } };
  const state = () => JSON.parse(read(path.join(root, 'updater-state.json')) || '{}');
  const current = () => read(path.join(app, 'Contents/Resources/release.txt')).trim();
  const logs = () => { try { return fs.readdirSync(path.join(data, 'logs')).filter(n => n.endsWith('.log')).map(n => read(path.join(data, 'logs', n))).join('\n'); } catch { return ''; } };
  const count = text => logs().split(text).length - 1;
  const started = r => count(`啟動 Clode Myriagent ${r.version}（${r.build}）`);
  // 執行中的 app（換版幫手也是同一個執行檔，帶 --apply-update）
  const apps = (where = dir) => execFileSync('/bin/ps', ['-axww', '-o', 'pid=,command='], { encoding: 'utf8', maxBuffer: 1 << 24 }).split('\n')
    .filter(l => (l.includes(where) || l.includes(root)) && /Contents\/MacOS\/Myriagent/.test(l) && !/sudo|launchctl/.test(l) && !l.includes('--apply-update'))
    .map(l => Number(l.trim().split(' ')[0]));
  const env = {
    HOME: home, USER: user[0], LOGNAME: user[0], SHELL: '/bin/zsh', PATH: '/usr/bin:/bin:/usr/sbin:/sbin', TMPDIR: '/private/tmp/',
    CLAUDE_CONFIG_DIR: path.join(dir, 'empty/claude'), CODEX_HOME: path.join(dir, 'empty/codex'), GROK_HOME: path.join(dir, 'empty/grok'),
    MYRIAGENT_AGENT_DATA: data, MYRIAGENT_UPDATE_E2E: '1', MYRIAGENT_UPDATE_E2E_ROOT: root, MYRIAGENT_UPDATE_E2E_SOURCE: source, MYRIAGENT_UPDATE_E2E_FAST: '1',
    MYRIAGENT_UPDATE_E2E_CRASH_RELEASE: v3.release,
  };
  const launch = (exe, ...rest) => spawn('/bin/launchctl', ['asuser', user[1], '/usr/bin/sudo', '-u', user[0], '/usr/bin/env', '-i',
    ...Object.entries(env).map(([k, v]) => `${k}=${v}`), exe, ...rest], { stdio: ['ignore', fs.openSync(path.join(dir, 'stdout.txt'), 'a'), fs.openSync(path.join(dir, 'stdout.txt'), 'a')] });
  const exitOf = (child, ms) => new Promise(r => { child.on('exit', c => r(c ?? -1)); setTimeout(() => r(null), ms); });
  // 改來源：套件、清單、簽章先放好，最後才換 latest.json
  const offer = release => {
    for (const n of fs.readdirSync(dir).filter(n => n.startsWith(`myriagent-${release}-`)))
      if (!fs.existsSync(path.join(source, n))) fs.linkSync(path.join(dir, n), path.join(source, n));
    fs.writeFileSync(path.join(source, 'latest.new'), JSON.stringify({ release }));
    fs.renameSync(path.join(source, 'latest.new'), path.join(source, 'latest.json'));
  };
  const checks = async n => { const seen = new Set([state().LastCheckAt]); return until(() => { seen.add(state().LastCheckAt); return seen.size > n; }, 60000); };
  // 簽章要連裡面每個檔都合格；執行檔要能執行；不能留下隔離標記
  const healthy = bundle => {
    const sign = spawnSync('/usr/bin/codesign', ['--verify', '--deep', '--strict', bundle], { encoding: 'utf8' });
    const modes = ['MacOS/Myriagent', 'Resources/bin/myriagent-remote', 'Resources/bin/myriagent-schedule'].every(f => (fs.statSync(path.join(bundle, 'Contents', f)).mode & 0o111) === 0o111);
    const extra = fs.readdirSync(bundle).filter(n => n !== 'Contents');
    return { ok: sign.status === 0 && modes && extra.length === 0, note: `${sign.status === 0 ? '簽章合格' : sign.stderr.trim()}${modes ? '' : '、執行權限不對'}${extra.length ? `、多了 ${extra}` : ''}` };
  };

  try {
    for (const d of [data, source, unpacked, path.join(dir, 'empty/claude'), path.join(dir, 'empty/codex'), path.join(dir, 'empty/grok'), root]) fs.mkdirSync(d, { recursive: true });
    fs.writeFileSync(path.join(data, 'settings.json'), '{ "AutoUpdateCli": false, "Notifications": false, "CloseToTray": false }');
    for (const r of [v1, v3]) execFileSync('/usr/bin/ditto', ['-x', '-k', path.join(dir, zipOf(r.release)), path.join(unpacked, `${r.release}.app`)]);
    // 套件在 zip 裡不帶執行權限：這兩份是「從磁碟映像拿到的」，自己補上
    for (const r of [v1, v3]) execFileSync('/bin/chmod', ['755', exeIn(path.join(unpacked, `${r.release}.app`)), ...['myriagent-remote', 'myriagent-schedule'].map(t => path.join(unpacked, `${r.release}.app`, 'Contents/Resources/bin', t))]);
    // 竄改：v2 的套件改掉中間的一個位元組
    fs.copyFileSync(path.join(dir, zipOf(v2.release)), path.join(dir, zipOf(TAMPERED)));
    const fd = fs.openSync(path.join(dir, zipOf(TAMPERED)), 'r+'), one = Buffer.alloc(1), middle = fs.fstatSync(fd).size >> 1;
    fs.readSync(fd, one, 0, 1, middle); one[0] ^= 0xff; fs.writeSync(fd, one, 0, 1, middle); fs.closeSync(fd);
    fs.linkSync(path.join(dir, zipOf(v2.release)), path.join(dir, zipOf(WRONG_KEY)));
    execFileSync('/usr/sbin/chown', ['-R', `${user[0]}:staff`, dir, root]);

    const code = await exitOf(launch(exeIn(path.join(unpacked, `${v1.release}.app`)), '--install-here'), 60000);
    const h1 = code === 0 ? healthy(app) : { ok: false, note: '' };
    if (!step('安裝 v1', h1.ok && current() === v1.release && state().Current === v1.release, `結束碼 ${code}，${current()}，${h1.note}`)) return 1;

    offer(TAMPERED);
    launch(exeIn(app));
    if (!step('啟動 v1', await until(() => started(v1) >= 1, 60000))) return 1;
    const refused = async (name, release, reason, stay) => {
      const twice = await checks(2), s = state();
      return step(name, twice && current() === stay.release && s.Current === stay.release && !s.Staged && (release === v1.release || !fs.existsSync(path.join(root, 'versions', release)))
        && (reason === null || count(`新版 ${release} 沒有備妥：${reason}`) >= 1), `${twice ? '檢查過兩次' : '沒有再檢查'}，仍是 ${current()}`);
    };
    await refused('竄改的套件不裝', TAMPERED, '下載的檔案雜湊不符', v1);
    step('竄改的那一版列壞版', JSON.stringify(state().Bad ?? '').includes(TAMPERED));
    offer(WRONG_KEY);
    await refused('別把金鑰簽的不裝', WRONG_KEY, '簽章不符', v1);

    let watch = Date.now();
    const oldPid = apps()[0];
    offer(v2.release);
    const switched = await until(() => state().Current === v2.release && started(v2) >= 1, 120000);
    const single = await until(() => apps().length === 1 && apps()[0] !== oldPid, 30000);
    const resumeGone = await until(() => !fs.existsSync(path.join(data, 'update', 'resume.json')), 30000);
    const settled = await until(() => state().LastResult === `已更新到 ${v2.version}`, 30000);
    const h2 = healthy(app);
    if (!step('換版到 v2', switched && single && resumeGone && settled && h2.ok && current() === v2.release && state().Previous === v1.release
      && fs.existsSync(path.join(data, 'backups', `pre-${v2.release}`, 'settings.json')), `${((Date.now() - watch) / 1000).toFixed(0)} 秒，app ${apps().length} 個，${h2.note}，${state().LastResult}`)) return 1;
    step('換下來的那一包刪掉了', fs.readdirSync(root).filter(n => n.endsWith('.app')).length === 1, fs.readdirSync(root).join('、'));

    offer(v1.release);
    await refused('降版不裝', v1.release, null, v2);

    watch = Date.now();
    offer(v3.release);
    const bad = await until(() => JSON.stringify(state().Bad ?? '').includes(v3.release), 180000);
    const back = await until(() => apps().length === 1 && state().Current === v2.release && current() === v2.release, 60000);
    const h3 = healthy(app);
    step('v3 一啟動就當掉：退回 v2', bad && back && h3.ok && count('端到端測試：這一版模擬啟動就當掉') === 2 && state().LastResult === `新版 ${v3.version} 啟動失敗，已退回 ${v2.version}`,
      `${((Date.now() - watch) / 1000).toFixed(0)} 秒，${state().LastResult}，${h3.note}`);
    step('沒有殘留', !fs.readdirSync(path.join(root, 'versions')).some(n => n.startsWith('.partial-')) && !(fs.existsSync(path.join(root, 'staging')) && fs.readdirSync(path.join(root, 'staging')).some(n => n.endsWith('.partial'))));

    watch = Date.now();
    const newer = path.join(unpacked, `${v3.release}.app`), before = apps()[0], startsBefore = started(v3);
    const asked = await exitOf(launch(exeIn(newer)), 30000);
    const took = await until(() => apps().length === 1 && apps()[0] !== before && started(v3) === startsBefore + 1, 90000);
    step('直接開較新的一份：舊的交棒', asked === 0 && took && current() === v2.release, `${((Date.now() - watch) / 1000).toFixed(0)} 秒，請求的結束碼 ${asked}`);
  } catch (e) {
    step('例外', false, e.stack);
  } finally {
    for (const pid of apps()) { try { process.kill(pid, 'SIGTERM'); } catch { /* 剛結束 */ } }
    await until(() => apps().length === 0, 8000);
    for (const pid of apps()) { try { process.kill(pid, 'SIGKILL'); } catch { /* 剛結束 */ } }
    step('沒有留下程序', await until(() => apps().length === 0, 3000));
    if (failed) console.log(`—— 記錄的最後幾行 ——\n${logs().split('\n').slice(-60).join('\n')}\n—— stdout ——\n${read(path.join(dir, 'stdout.txt')).slice(-2000)}\n${JSON.stringify(state(), null, 1)}`);
    if (inApplications) fs.rmSync(root, { recursive: true, force: true });
  }
  console.log(failed ? '有檢查失敗' : '全部通過');
  return failed ? 1 : 0;
}
