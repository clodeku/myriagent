// 帳戶登入的到期（AccountView.loginExpiresAt；目前只有 Claude：憑證檔的 refreshTokenExpiresAt）：純規則。
// 沒有 import、不碰 DOM、不讀時鐘：現在時間一律由呼叫端傳入，日期文字也由呼叫端格式化（tools/ui-probe/rules.test.mjs 直接匯入測試）。
// 到期由 Anthropic 決定、app 不能延長；CLI 自動換發 8 小時的存取權杖不會讓它往後延（2026-10-23 實測），重新登入才會重新起算。
// Claude CLI 自己在剩 3 天時提醒「run /login to renew」，這裡用同一個門檻。

const MINUTE = 60_000;
const HOUR = 60 * MINUTE;
const DAY = 24 * HOUR;

/**
 * 宿主對「登入過、現在不能用了」的帳戶寫的說明開頭（AccountRules.DescribeUnavailable；舊版只有「登入已失效」）。
 * 從沒登入過、自己登出的是「尚未登入…」。remoterules.js、accountrules.js 各有同樣的一條（都沒有 import），改的時候一起改
 */
const LOGIN_ENDED = /^登入已(到期|失效)/;

/** 輸入框上方剩多久開始提醒（只有瀏覽器版：側欄在手機上是抽屜，平常看不到帳戶卡的標示） */
export const LOGIN_BAND_SOON_MS = DAY;

/** 剩多久開始提醒（同 Claude CLI 與 remoterules.LOGIN_EXPIRING_MS） */
export const LOGIN_SOON_MS = 3 * DAY;

/**
 * 登入的到期：{ at, left, level, short, phrase }，沒有到期資料、從沒登入過、不是本機帳戶回 null。瀏覽器版以某一台的那一格（AccountDeviceView）呼叫。
 * 未登入而宿主說是到期或失效的（LOGIN_ENDED）：level 是 'expired'、at 是 null，另帶 text（宿主寫的說明，含時間）。
 * level：'ok'（還久）｜'soon'（剩 3 天內）｜'expired'（已過，CLI 還沒發現：下次換發權杖會失敗、變成未登入）；
 * short：帳戶卡上的剩餘時間（2d／5h／45m／<1m，無條件捨去；已過是「到期」）；phrase：說明裡的「2 天後」「5 小時後」（已過是空字串）
 */
export function loginExpiry(account, now) {
  if (!account || typeof account !== 'object' || account.remoteOnly === true) return null;
  if (account.status === 'notLoggedIn') {
    const ended = typeof account.statusText === 'string' ? LOGIN_ENDED.exec(account.statusText) : null;
    return ended ? { at: null, left: 0, level: 'expired', short: ended[1], phrase: '', text: account.statusText } : null;
  }
  if (account.status !== 'ready') return null;
  const at = account.loginExpiresAt;
  if (typeof at !== 'number' || !Number.isFinite(at) || at <= 0 || typeof now !== 'number' || !Number.isFinite(now)) return null;
  const left = at - now;
  const level = left <= 0 ? 'expired' : left <= LOGIN_SOON_MS ? 'soon' : 'ok';
  return { at, left, level, short: shortLeft(left), phrase: phraseLeft(left) };
}

function shortLeft(left) {
  if (left <= 0) return '到期';
  if (left >= DAY) return Math.floor(left / DAY) + 'd';
  if (left >= HOUR) return Math.floor(left / HOUR) + 'h';
  if (left >= MINUTE) return Math.floor(left / MINUTE) + 'm';
  return '<1m';
}

function phraseLeft(left) {
  if (left <= 0) return '';
  if (left >= DAY) return Math.floor(left / DAY) + ' 天後';
  if (left >= HOUR) return Math.floor(left / HOUR) + ' 小時後';
  if (left >= MINUTE) return Math.floor(left / MINUTE) + ' 分鐘後';
  return '不到 1 分鐘後';
}

/** 說明文字（帳戶頁的一行、側欄卡片與標示的提示）；x＝loginExpiry 的結果，dateText＝呼叫端格式化的到期時間（例如 11/12 11:40） */
export function loginExpiryText(x, dateText) {
  if (!x) return '';
  if (x.text) return x.text;
  const when = dateText ? String(dateText) : '';
  if (x.level === 'expired') return '登入已到期' + (when ? '（' + when + '）' : '') + '，請重新登入';
  if (x.level === 'soon') return '登入將在 ' + x.phrase + '到期' + (when ? '（' + when + '）' : '') + '，重新登入後會重新起算';
  return '登入到期：' + (when ? when + '（' + x.phrase + '）' : x.phrase);
}

/**
 * 瀏覽器版的帳戶是各電腦合起來的：這個帳戶在哪幾台快到期、已到期（loginExpiry 的 soon、expired），最急的在前。
 * devices 是 remote.devices；已撤銷、離線的（現在沒辦法替它登入）、登入的是別的帳號（身分不符）的不列。回傳 [{ deviceId, deviceName, x }]
 */
export function deviceLogins(account, devices, now) {
  if (!account || typeof account !== 'object' || !Array.isArray(account.devices)) return [];
  const byId = new Map((Array.isArray(devices) ? devices : []).filter((d) => d && typeof d === 'object').map((d) => [d.id, d]));
  const out = [];
  for (const c of account.devices) {
    if (!c || typeof c !== 'object' || c.identityOk === false) continue;
    const d = byId.get(c.deviceId);
    if (!d || d.revoked || d.online !== true) continue;
    const x = loginExpiry(c, now);
    if (x && x.level !== 'ok') out.push({ deviceId: d.id, deviceName: d.name || c.deviceName || d.id, x });
  }
  return out.sort((a, b) => a.x.left - b.x.left);
}

/**
 * 輸入框上方的登入提示（2026-12-23 使用者要求：登入到期要說清楚，不然會以為程式壞掉）：對話用的帳戶現在不能用（未登入）、已到期，
 * 瀏覽器版另外在剩 1 天內先提醒。
 * o：{ label 帳戶名稱, cell 本機帳戶或那台的那一格, deviceName 在哪台（本機是 null）, where 'here'｜'hub'｜'peer', busy 正在登入, now, dateText 到期時間的文字 }；
 * where 是 'peer'（桌面上其他電腦的對話）沒有按鈕：Claude 的登入網址只有那台與瀏覽器版拿得到。
 * 回傳 { level: 'expired'｜'soon', text, title, button（沒有是 null）, busy }，不必提示回 null
 */
export function loginBand(o) {
  const c = o && o.cell;
  if (!c || typeof c !== 'object' || c.identityOk === false) return null;
  const who = (o.deviceName ? o.deviceName + ' 的' : '') + '「' + (o.label || '這個帳戶') + '」';
  const x = loginExpiry(c, o.now);
  let level = 'expired';
  let text;
  if (c.status === 'notLoggedIn') text = x ? who + x.text : who + '還沒有登入，登入之後才能送出';
  else if (x && x.level === 'expired') text = who + loginExpiryText(x, o.dateText);
  else if (x && x.level === 'soon' && o.where === 'hub' && x.left <= LOGIN_BAND_SOON_MS) {
    level = 'soon';
    text = who + '的登入 ' + x.phrase + '到期' + (o.dateText ? '（' + o.dateText + '）' : '') + '，先重新登入就不會中斷';
  } else return null;
  const again = !!x;
  const peer = o.where === 'peer';
  const busy = o.busy === true;
  return {
    level,
    text: peer ? text + '（到那台電腦，或用手機的網頁版登入）' : text,
    title: text + (again ? '\n登入的期限由登入那一刻起算（Claude 約 30 天），平常使用不會延長；到期前後重新登入，就重新起算。不是程式壞掉。' : ''),
    button: peer ? null : busy ? (o.where === 'hub' ? '看登入步驟' : '登入中…') : again ? '重新登入' : '登入',
    busy,
  };
}
