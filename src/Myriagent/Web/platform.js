// 這個 app 跑在哪個作業系統上的用語與按鍵。只看桌面 app 自己（Mac 版的原生外殼在 <html> 標 data-platform="mac"）；
// 瀏覽器版一律照一般的寫法：⌘N、⌘W 這些鍵在瀏覽器裡是瀏覽器自己的。對話所在的電腦是什麼系統是另一回事，路徑的寫法看路徑本身（isPosixPath）。

export const isMac = typeof document !== 'undefined' && !!document.documentElement && document.documentElement.dataset.platform === 'mac';

export const SYSTEM = isMac ? 'macOS' : 'Windows';
/** 一律用在句子中間：英文名稱前後自帶空白 */
export const FILE_MANAGER = isMac ? ' Finder ' : '檔案總管';
export const TRAY = isMac ? '選單列' : '系統匣';
export const CREDENTIAL_STORE = isMac ? '這台 Mac 的鑰匙圈' : 'Windows 認證管理員';
export const SCHEDULER = isMac ? 'launchd' : '工作排程器';

/** 介面上寫的快捷鍵：Mac 把「Ctrl+Shift+M」寫成「⇧⌘M」 */
export function keyLabel(text, mac = isMac) {
  return mac ? text.replace(/Ctrl\+(Shift\+)?/g, (_, shift) => (shift ? '⇧' : '') + '⌘') : text;
}

/** app 快捷鍵的主要修飾鍵按著沒有：Mac 是 ⌘（Ctrl 在 Mac 的文字框是移動游標），其他是 Ctrl */
export function accel(e, mac = isMac) {
  return mac ? !!e.metaKey && !e.ctrlKey && !e.altKey : !!e.ctrlKey && !e.metaKey && !e.altKey;
}

/** Mac、Linux 寫法的完整路徑（/Users/…）；Windows 的是 C:\… 或 \\電腦\… */
export function isPosixPath(p) {
  return typeof p === 'string' && p.startsWith('/') && !p.startsWith('//');
}

/** 這個路徑用的分隔字元 */
export function separatorOf(p) {
  return isPosixPath(p) ? '/' : '\\';
}

/** 在資料夾底下接一段相對路徑（電腦之間傳的相對路徑一律用反斜線）：照資料夾那台的寫法 */
export function joinPath(folder, relative) {
  const sep = separatorOf(folder);
  return folder.replace(/[\\/]+$/, '') + sep + (sep === '/' ? relative.replace(/\\/g, '/') : relative);
}
